using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Comfort.Common;
using Diz.DependencyManager;
using Diz.Jobs;
using Diz.Resources;
using EFT;
using EFT.AssetsManager;
using EFT.CameraControl;
using EFT.Hideout;
using EFT.Interactive;
using EFT.InventoryLogic;
using EFT.UI.WeaponModding;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room fixes for EFT.ObjectsFactory.Pools bundle refcount leaks, orphaned incomplete/faulted
/// pool entries, leaked PlayerZombieAssetPool instances, Pools.Dispose() double-dispose/NRE bugs,
/// cross-raid DontDestroy Item/Ammo pool retention bloat, DependencyGraph.Token leaks
/// (PlayerBody.SlotView, HideoutAreaStashController, WeaponPreview, TokenContainer.ReleaseInternal,
/// ItemIconCreator.RenderModel), and DLSSWrapper.OnDestroy() RenderTexture/CommandBuffer leaks.
/// Safe and active on solo SPT, FIKA Host/Client, and FIKA Headless (UI/GPU-only hooks skipped on Headless).
/// </summary>
internal static class AssetPoolFixes
{
    private readonly struct ActiveInitLoop
    {
        public readonly WeakReference<ObjectsFactory.Pools> PoolsRef;
        public readonly Task Task;
        public readonly CancellationToken CancellationToken;

        public ActiveInitLoop(WeakReference<ObjectsFactory.Pools> poolsRef, Task task, CancellationToken cancellationToken)
        {
            PoolsRef = poolsRef;
            Task = task;
            CancellationToken = cancellationToken;
        }
    }

    private static readonly object ActiveInitLock = new();
    private static readonly List<ActiveInitLoop> ActiveInitLoops = new(8);
    private static readonly List<(ResourceKey Key, UnloadLeftoverAction Action)> ScratchUnloadActions = new(64);
    private static readonly List<ResourceKey> ScratchRemoveKeys = new(256);
    private static readonly List<Joint> ScratchWeaponJoints = new(4);
    private static readonly List<CommonTransportee> ScratchWeaponTransportees = new(4);
    private static readonly Action EmptyAction = static () => { };

    private static ConditionalWeakTable<PlayerBody.SlotView, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>> SlotViewTokens = new();
    private static ConditionalWeakTable<StashItemModel, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>> StashItemModelTokens = new();

    private static bool _weaponPreviewIlMatched;
    private static bool _iconRenderCatchIlMatched;
    private static FieldInfo? _iconRenderTokenField;
    private static string? _iconRenderCatchFailureReason;

    // Non-publicized Unity.Postprocessing.Runtime.dll field refs for DLSSWrapper.OnDestroy() cleanup.
    private static AccessTools.FieldRef<DLSSWrapper, RenderTexture?>? _dlssTextureBuffer;
    private static AccessTools.FieldRef<DLSSWrapper, RenderTexture?>? _dlssSrcCopyUav;
    private static AccessTools.FieldRef<DLSSWrapper, RenderTexture?>? _dlssMotionVectorsCopy;
    private static AccessTools.FieldRef<DLSSWrapper, RenderTexture?>? _dlssDepthCopy;
    private static AccessTools.FieldRef<DLSSWrapper, Mesh?>? _dlssMesh;
    private static AccessTools.FieldRef<DLSSWrapper, CommandBuffer?>? _dlssCmdBufEvaluate;
    private static AccessTools.FieldRef<DLSSWrapper, CommandBuffer?>? _dlssCmdBufCopy;
    private static AccessTools.FieldRef<DLSSWrapper, int>? _dlssHandle;
    private static AccessTools.FieldRef<DLSSWrapper, bool>? _dlssCreatedBuffers;
    private static AccessTools.FieldRef<DLSSWrapper, IntPtr>? _dlssSrcCopyUavPtr;
    private static AccessTools.FieldRef<DLSSWrapper, IntPtr>? _dlssMotionVectorsCopyPtr;
    private static AccessTools.FieldRef<DLSSWrapper, IntPtr>? _dlssDepthCopyPtr;
    private static AccessTools.FieldRef<DLSSWrapper, IntPtr>? _dlssTextureBufferPtr;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static int _releasedDuplicateTokens;
    private static int _destroyedOrphanedPoolObjects;
    private static int _strippedPooledWeaponPhysics;
    private static int _releasedSlotViewTokens;
    private static int _releasedHideoutTokens;
    private static int _releasedWeaponPreviewTokens;
    private static int _releasedContainerChildTokens;
    private static int _releasedFaultedIconTokens;
    private static int _releasedDlssResources;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;
        _releasedDuplicateTokens = 0;
        _destroyedOrphanedPoolObjects = 0;
        _strippedPooledWeaponPhysics = 0;
        _releasedSlotViewTokens = 0;
        _releasedHideoutTokens = 0;
        _releasedWeaponPreviewTokens = 0;
        _releasedContainerChildTokens = 0;
        _releasedFaultedIconTokens = 0;
        _releasedDlssResources = 0;
        _weaponPreviewIlMatched = false;
        _iconRenderCatchIlMatched = false;
        _iconRenderTokenField = null;
        _iconRenderCatchFailureReason = null;
        SlotViewTokens = new ConditionalWeakTable<PlayerBody.SlotView, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>>();
        StashItemModelTokens = new ConditionalWeakTable<StashItemModel, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>>();

        InstallPatches(harmony);

        if (Settings.DetailedPatchLogging.Value)
        {
            string scope = RuntimeGate.IsHeadless
                ? "ObjectsFactory.Pools and DependencyGraph.Token leak hooks (headless subset)."
                : "ObjectsFactory.Pools, DependencyGraph.Token, and DLSSWrapper leak hooks.";
            log.LogInfo($"[AssetPoolFixes] Initialized {scope}");
        }
    }

    public static void OnRaidEnd()
    {
        if (!_initialized)
            return;

        PruneCompletedInitLoops();
    }

    public static void Shutdown()
    {
        if (!_initialized)
            return;

        lock (ActiveInitLock)
        {
            ActiveInitLoops.Clear();
        }
        ScratchUnloadActions.Clear();
        ScratchRemoveKeys.Clear();
        ScratchWeaponJoints.Clear();
        ScratchWeaponTransportees.Clear();
        SlotViewTokens = new ConditionalWeakTable<PlayerBody.SlotView, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>>();
        StashItemModelTokens = new ConditionalWeakTable<StashItemModel, OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>>();
        _dlssTextureBuffer = null;
        _dlssSrcCopyUav = null;
        _dlssMotionVectorsCopy = null;
        _dlssDepthCopy = null;
        _dlssMesh = null;
        _dlssCmdBufEvaluate = null;
        _dlssCmdBufCopy = null;
        _dlssHandle = null;
        _dlssCreatedBuffers = null;
        _dlssSrcCopyUavPtr = null;
        _dlssMotionVectorsCopyPtr = null;
        _dlssDepthCopyPtr = null;
        _dlssTextureBufferPtr = null;
        _weaponPreviewIlMatched = false;
        _iconRenderCatchIlMatched = false;
        _iconRenderTokenField = null;
        _iconRenderCatchFailureReason = null;
        _releasedDuplicateTokens = 0;
        _destroyedOrphanedPoolObjects = 0;
        _strippedPooledWeaponPhysics = 0;
        _releasedSlotViewTokens = 0;
        _releasedHideoutTokens = 0;
        _releasedWeaponPreviewTokens = 0;
        _releasedContainerChildTokens = 0;
        _releasedFaultedIconTokens = 0;
        _releasedDlssResources = 0;
        _log = null;
        _initialized = false;
    }

    private static void InstallPatches(Harmony harmony)
    {
        try
        {
            Type poolsType = typeof(ObjectsFactory.Pools);

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    poolsType,
                    nameof(ObjectsFactory.Pools.AddToken),
                    new[] { typeof(ResourceKey), typeof(DependencyGraph<IEasyBundle>.Token) }),
                nameof(AddTokenPrefix));

            PatchPostfix(
                harmony,
                AccessTools.Method(
                    poolsType,
                    nameof(ObjectsFactory.Pools.InitAndFillPools),
                    new[]
                    {
                        typeof(IList<ObjectsFactory.PoolResourceInfo>),
                        typeof(ObjectsFactory.AssemblyType),
                        typeof(YieldDelegate),
                        typeof(IProgress<int>),
                        typeof(CancellationToken),
                    }),
                nameof(InitAndFillPoolsPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(poolsType, nameof(ObjectsFactory.Pools.UnloadPools), Type.EmptyTypes),
                nameof(UnloadPoolsPostfix));

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    poolsType,
                    nameof(ObjectsFactory.Pools.Dispose),
                    new[] { typeof(Action<IAssetPool>) }),
                nameof(PoolsDisposePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(WeaponPrefab),
                    nameof(WeaponPrefab.ReturnToPool),
                    Type.EmptyTypes),
                nameof(WeaponPrefabReturnToPoolPrefix),
                Priority.First);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(InstallPatches));
        }

        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(ObjectsFactory.Pools),
                    nameof(ObjectsFactory.Pools.UnloadUselessPools),
                    new[] { typeof(int), typeof(int) }),
                nameof(UnloadUselessPoolsPrefix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FlushItemPoolsOnRaidExit, ex, nameof(InstallPatches));
        }

        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(AssetPoolObject),
                    nameof(AssetPoolObject.ReturnToPool),
                    Type.EmptyTypes),
                nameof(AssetPoolObjectReturnToPoolPrefix),
                Priority.Low);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FlushItemPoolsOnRaidExit, ex, nameof(InstallPatches));
        }

        InstallBundleTokenLeakPatches(harmony);

        if (!RuntimeGate.IsHeadless)
        {
            InstallClientOnlyLeakPatches(harmony);
        }
    }

    private static void InstallBundleTokenLeakPatches(Harmony harmony)
    {
        // 1A. PlayerBody.SlotView bundle token leak (active on Solo, FIKA Host/Client, Spectator, and Headless).
        try
        {
            Type slotViewType = typeof(PlayerBody.SlotView);

            PatchPrefix(
                harmony,
                AccessTools.Method(slotViewType, nameof(PlayerBody.SlotView.CreateItemAsync), new[] { typeof(Item) }),
                nameof(SlotViewCreateItemAsyncPrefix));

            PatchPostfix(
                harmony,
                AccessTools.Method(slotViewType, nameof(PlayerBody.SlotView.DestroyCurrentModel), Type.EmptyTypes),
                nameof(SlotViewDestroyCurrentModelPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(slotViewType, nameof(PlayerBody.SlotView.Dispose), Type.EmptyTypes),
                nameof(SlotViewDisposePostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.OnDestroy), Type.EmptyTypes),
                nameof(PlayerBodyOnDestroyPostfix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] PlayerBody.SlotView token leak hooks skipped: {ex.Message}");
        }

        // 1D. DependencyGraph<IEasyBundle>.TokenContainer.ReleaseInternal (Mono gshared-safe).
        try
        {
            MethodInfo? mReleaseInternal = AccessTools.Method(
                typeof(DependencyGraph<IEasyBundle>.TokenContainer),
                nameof(DependencyGraph<IEasyBundle>.TokenContainer.ReleaseInternal),
                Type.EmptyTypes);
            PatchPrefix(harmony, mReleaseInternal, nameof(TokenContainerReleaseInternalPrefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] TokenContainer.ReleaseInternal hook skipped: {ex.Message}");
        }
    }

    private static void InstallClientOnlyLeakPatches(Harmony harmony)
    {
        // 1B. HideoutAreaStashController.SpawnNewItem + Dispose + StashItemModel.Dispose.
        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(HideoutAreaStashController),
                    nameof(HideoutAreaStashController.SpawnNewItem),
                    new[] { typeof(Item), typeof(CancellationTokenSource) }),
                nameof(HideoutSpawnNewItemPrefix));

            PatchPostfix(
                harmony,
                AccessTools.Method(
                    typeof(HideoutAreaStashController),
                    nameof(HideoutAreaStashController.Dispose),
                    Type.EmptyTypes),
                nameof(HideoutStashControllerDisposePostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(StashItemModel), nameof(StashItemModel.Dispose), Type.EmptyTypes),
                nameof(StashItemModelDisposePostfix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] HideoutAreaStashController token leak hooks skipped: {ex.Message}");
        }

        // 1C. WeaponPreview cancel & close/destroy token leaks (preserves CG_SetupItemPreview.method_1 patches).
        try
        {
            MethodInfo? mSetupPreview = AccessTools.Method(
                typeof(WeaponPreview),
                nameof(WeaponPreview.SetupItemPreview),
                new[]
                {
                    typeof(Item),
                    typeof(Action),
                    typeof(Action),
                    typeof(Callback),
                    typeof(bool),
                    typeof(Vector3?),
                    typeof(bool),
                });
            if (mSetupPreview != null)
            {
                bool ilOk = ManipulatorInstaller.Patch(
                    harmony,
                    mSetupPreview,
                    typeof(AssetPoolFixes),
                    nameof(WeaponPreviewSetupIlManipulator),
                    () => _weaponPreviewIlMatched);
                if (!ilOk)
                    _log?.LogWarning("[AssetPoolFixes] WeaponPreview.SetupItemPreview WaitForAllBundles IL shape did not match; cancel-leak manipulator removed.");

                PatchPostfix(harmony, mSetupPreview, nameof(WeaponPreviewSetupItemPreviewPostfix));
            }
            else
            {
                _log?.LogWarning("[AssetPoolFixes] WeaponPreview.SetupItemPreview not found; preview token leak fix skipped.");
            }

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(WeaponPreview), nameof(WeaponPreview.OnDestroy), Type.EmptyTypes),
                nameof(WeaponPreviewOnDestroyPostfix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] WeaponPreview token leak hooks skipped: {ex.Message}");
        }

        // 1E. ItemIconCreator.RenderModel fault-path token leak (composable with MipStreamingFix MoveNext IL patch).
        try
        {
            MethodInfo? mRenderModel = AccessTools.Method(
                typeof(ItemIconCreator),
                nameof(ItemIconCreator.RenderModel),
                new[] { typeof(Item), typeof(IconCreatorBase<Item, ItemIcon>.SpriteFactory) });
            Type? smType = mRenderModel?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            MethodInfo? moveNext = smType != null ? AccessTools.Method(smType, "MoveNext", Type.EmptyTypes) : null;
            FieldInfo? tokenField = null;
            int tokenFieldCount = 0;
            if (smType != null)
            {
                foreach (FieldInfo f in smType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (f.FieldType == typeof(DependencyGraph<IEasyBundle>.Token))
                    {
                        tokenField = f;
                        tokenFieldCount++;
                    }
                }
            }

            if (moveNext != null && tokenField != null && tokenFieldCount == 1)
            {
                _iconRenderTokenField = tokenField;
                _iconRenderCatchFailureReason = null;
                bool ilOk = ManipulatorInstaller.Patch(
                    harmony,
                    moveNext,
                    typeof(AssetPoolFixes),
                    nameof(ItemIconRenderModelCatchManipulator),
                    () => _iconRenderCatchIlMatched);
                if (!ilOk)
                {
                    _log?.LogWarning(
                        $"[AssetPoolFixes] ItemIconCreator.RenderModel MoveNext catch IL shape did not match ({_iconRenderCatchFailureReason ?? "unknown"}); manipulator removed.");
                }
            }
            else
            {
                _log?.LogWarning(
                    $"[AssetPoolFixes] ItemIconCreator.RenderModel MoveNext/token field not resolved (moveNext={moveNext != null}, tokenFields={tokenFieldCount}); fault-path token leak fix skipped.");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] ItemIconCreator.RenderModel token leak hook skipped: {ex.Message}");
        }

        // 2. DLSSWrapper.OnDestroy() RenderTexture, Mesh, and CommandBuffer cleanup (Unity.Postprocessing.Runtime.dll).
        try
        {
            Type dlssType = typeof(DLSSWrapper);
            MethodInfo? mDlssDestroy = AccessTools.Method(dlssType, nameof(DLSSWrapper.OnDestroy), Type.EmptyTypes);
            if (mDlssDestroy != null)
            {
                _dlssTextureBuffer = AccessTools.FieldRefAccess<DLSSWrapper, RenderTexture?>("_textureBuffer");
                _dlssSrcCopyUav = AccessTools.FieldRefAccess<DLSSWrapper, RenderTexture?>("_srcCopyUAV");
                _dlssMotionVectorsCopy = AccessTools.FieldRefAccess<DLSSWrapper, RenderTexture?>("_motionVectorsCopy");
                _dlssDepthCopy = AccessTools.FieldRefAccess<DLSSWrapper, RenderTexture?>("_depthCopy");
                _dlssMesh = AccessTools.FieldRefAccess<DLSSWrapper, Mesh?>("_mesh");
                _dlssCmdBufEvaluate = AccessTools.FieldRefAccess<DLSSWrapper, CommandBuffer?>("_cmdBufEvaluate");
                _dlssCmdBufCopy = AccessTools.FieldRefAccess<DLSSWrapper, CommandBuffer?>("_cmdBufCopy");
                _dlssHandle = AccessTools.FieldRefAccess<DLSSWrapper, int>("_dlssHandle");
                _dlssCreatedBuffers = AccessTools.FieldRefAccess<DLSSWrapper, bool>("_createdDLSSBuffers");
                _dlssSrcCopyUavPtr = AccessTools.FieldRefAccess<DLSSWrapper, IntPtr>("_srcCopyUAVPtr");
                _dlssMotionVectorsCopyPtr = AccessTools.FieldRefAccess<DLSSWrapper, IntPtr>("_motionVectorsCopyPtr");
                _dlssDepthCopyPtr = AccessTools.FieldRefAccess<DLSSWrapper, IntPtr>("_depthCopyPtr");
                _dlssTextureBufferPtr = AccessTools.FieldRefAccess<DLSSWrapper, IntPtr>("_textureBufferPtr");

                PatchPostfix(harmony, mDlssDestroy, nameof(DlssWrapperOnDestroyPostfix));
            }
            else
            {
                _log?.LogWarning("[AssetPoolFixes] DLSSWrapper.OnDestroy not found; DLSS RT leak fix skipped.");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] DLSSWrapper.OnDestroy leak hook skipped: {ex.Message}");
        }
    }

    private static bool AddTokenPrefix(
        ObjectsFactory.Pools __instance,
        ResourceKey key,
        DependencyGraph<IEasyBundle>.Token? token,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (__instance == null
            || __instance.PoolsDictionary == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return true;
        }

        try
        {
            bool entryExists = __instance.PoolsDictionary.TryGetValue(key, out ObjectsFactory.Pools.AssetPoolData? existing);
            bool entryIsNull = entryExists && existing == null;
            bool existingTokenAlive = existing?.BundleToken != null && !existing.BundleToken._released;
            bool incomingTokenPresent = token != null;
            bool incomingTokenReleased = token != null && token._released;
            bool sameTokenRef = existing != null && ReferenceEquals(existing.BundleToken, token);

            AddTokenAction action = AssetPoolPolicy.DecideAddToken(
                entryExists,
                entryIsNull,
                existingTokenAlive,
                incomingTokenPresent,
                incomingTokenReleased,
                sameTokenRef);

            switch (action)
            {
                case AddTokenAction.AssignIncoming:
                    return true;

                case AddTokenAction.RepairNullEntryAndAssign:
                    __instance.PoolsDictionary[key] = new ObjectsFactory.Pools.AssetPoolData { BundleToken = token };
                    return false;

                case AddTokenAction.KeepExisting:
                    return false;

                case AddTokenAction.ReleaseIncomingAndKeepExisting:
                    if (token != null && !token._released)
                    {
                        token.Release();
                        int count = Interlocked.Increment(ref _releasedDuplicateTokens);
                        if (Settings.DetailedPatchLogging.Value && (count <= 5 || (count & 31) == 0))
                        {
                            _log?.LogInfo(
                                $"[AssetPoolFixes] AddToken: released duplicate bundle token for '{key.path}' (total prevented={count}).");
                        }
                    }
                    return false;

                default:
                    return true;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(AddTokenPrefix));
            return true;
        }
    }

    private static void InitAndFillPoolsPostfix(
        ObjectsFactory.Pools __instance,
        CancellationToken cancellationToken,
        Task? __result)
    {
        if (__instance == null || __result == null || __result.IsCompleted || cancellationToken.IsCancellationRequested)
            return;

        try
        {
            lock (ActiveInitLock)
            {
                PruneCompletedInitLoopsLocked();
                ActiveInitLoops.Add(new ActiveInitLoop(
                    new WeakReference<ObjectsFactory.Pools>(__instance),
                    __result,
                    cancellationToken));
            }
        }
        catch
        {
            // Passive tracking only; never interfere with pool initialization.
        }
    }

    private static void UnloadPoolsPostfix(ObjectsFactory.Pools __instance)
    {
        if (__instance == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        try
        {
            bool disposedZombiePlayerPool = false;
            AssetPool<PlayerZombiePoolObject>? zombiePool = __instance.PlayerZombieAssetPool;
            if (zombiePool != null)
            {
                __instance.PlayerZombieAssetPool = null;
                if (!zombiePool.IsDisposed)
                {
                    try
                    {
                        zombiePool.QuickDispose();
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[AssetPoolFixes] PlayerZombieAssetPool.QuickDispose failed: {ex.Message}");
                    }
                }
                disposedZombiePlayerPool = true;
            }

            Dictionary<ResourceKey, ObjectsFactory.Pools.AssetPoolData>? dict = __instance.PoolsDictionary;
            if (dict == null || dict.Count == 0)
            {
                if (disposedZombiePlayerPool && Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[AssetPoolFixes] UnloadPools: disposed leaked PlayerZombieAssetPool.");
                return;
            }

            bool hasUncanceledInit = HasUncanceledActiveInit(__instance);
            int cleanedZombies = 0;

            ScratchUnloadActions.Clear();
            try
            {
                foreach (KeyValuePair<ResourceKey, ObjectsFactory.Pools.AssetPoolData> pair in dict)
                {
                    ObjectsFactory.Pools.AssetPoolData? data = pair.Value;
                    Task<IAssetPool>? task = data?.Source?.Task;
                    UnloadLeftoverAction action = AssetPoolPolicy.ClassifyUnloadLeftover(
                        dataIsNull: data == null,
                        hasSource: data?.Source != null,
                        taskCompleted: task != null && task.IsCompleted,
                        taskCanceled: task != null && task.IsCanceled,
                        taskFaulted: task != null && task.IsFaulted,
                        dontDestroy: data != null && data.DontDestroy,
                        hasUncanceledActiveInit: hasUncanceledInit);

                    if (action != UnloadLeftoverAction.Keep)
                        ScratchUnloadActions.Add((pair.Key, action));
                }

                for (int i = 0; i < ScratchUnloadActions.Count; i++)
                {
                    (ResourceKey key, UnloadLeftoverAction action) = ScratchUnloadActions[i];
                    switch (action)
                    {
                        case UnloadLeftoverAction.RemoveKeyOnly:
                            if (dict.Remove(key))
                                cleanedZombies++;
                            break;

                        case UnloadLeftoverAction.CancelReleaseAndRemove:
                            if (dict.TryGetValue(key, out ObjectsFactory.Pools.AssetPoolData? zombieData))
                            {
                                dict.Remove(key);
                                if (zombieData != null)
                                {
                                    SafeCancel(zombieData.CancellationSource);
                                    SafeReleaseToken(zombieData);
                                }
                                cleanedZombies++;
                            }
                            break;

                        case UnloadLeftoverAction.SafeQuickDisposeAndRemove:
                            if (SafeRemovePool(__instance, key, quickDispose: true))
                                cleanedZombies++;
                            break;
                    }
                }
            }
            finally
            {
                ScratchUnloadActions.Clear();
            }

            if (Settings.DetailedPatchLogging.Value && (disposedZombiePlayerPool || cleanedZombies > 0))
            {
                _log?.LogInfo(
                    $"[AssetPoolFixes] UnloadPools: cleaned {cleanedZombies} zombie pool(s), " +
                    $"zombiePlayerPool={disposedZombiePlayerPool}, activeUncanceledInit={hasUncanceledInit}, remaining={dict.Count}.");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(UnloadPoolsPostfix));
        }
    }

    private static bool UnloadUselessPoolsPrefix(
        ObjectsFactory.Pools __instance,
        int currentRaidNumber,
        int diff,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (__instance == null || __instance.PoolsDictionary == null)
            return true;

        bool flushAll = RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FlushItemPoolsOnRaidExit);
        bool fixLeaks = RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks);
        if (!flushAll && !fixLeaks)
            return true;

        try
        {
            int effectiveDiff = AssetPoolPolicy.GetEffectiveRetentionDiff(diff, flushAll);
            Dictionary<ResourceKey, ObjectsFactory.Pools.AssetPoolData> dict = __instance.PoolsDictionary;

            ScratchRemoveKeys.Clear();
            int removed = 0;
            try
            {
                foreach (KeyValuePair<ResourceKey, ObjectsFactory.Pools.AssetPoolData> pair in dict)
                {
                    ObjectsFactory.Pools.AssetPoolData? data = pair.Value;
                    Task<IAssetPool>? task = data?.Source?.Task;
                    if (task != null
                        && task.IsCompleted
                        && !task.IsCanceled
                        && !task.IsFaulted
                        && data!.DontDestroy
                        && AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber, data.LastRaidUseNumber, effectiveDiff))
                    {
                        ScratchRemoveKeys.Add(pair.Key);
                    }
                }

                for (int i = 0; i < ScratchRemoveKeys.Count; i++)
                {
                    if (SafeRemovePool(__instance, ScratchRemoveKeys[i], quickDispose: false))
                        removed++;
                }
            }
            finally
            {
                ScratchRemoveKeys.Clear();
            }

            if (Settings.DetailedPatchLogging.Value && removed > 0)
            {
                _log?.LogInfo(
                    $"[AssetPoolFixes] UnloadUselessPools: evicted {removed} DontDestroy pool(s) " +
                    $"(raid={currentRaidNumber}, diff={diff}->{effectiveDiff}, remaining={dict.Count}).");
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(
                flushAll ? Settings.FlushItemPoolsOnRaidExit : Settings.FixAssetPoolLeaks,
                ex,
                nameof(UnloadUselessPoolsPrefix));
            return true;
        }
    }

    private static bool PoolsDisposePrefix(
        ObjectsFactory.Pools __instance,
        Action<IAssetPool>? disposeMethod,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (__instance == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return true;
        }

        try
        {
            SafeCancel(__instance._poolCancellationSource);

            AssetPool<PlayerPoolObject>? playerPool = __instance.PlayerAssetPool;
            if (playerPool != null)
            {
                __instance.PlayerAssetPool = null;
                SafeDisposePoolInstance(playerPool, disposeMethod, quickFallbackOnly: false);
            }

            AssetPool<PlayerZombiePoolObject>? zombiePool = __instance.PlayerZombieAssetPool;
            if (zombiePool != null)
            {
                __instance.PlayerZombieAssetPool = null;
                SafeDisposePoolInstance(zombiePool, disposeMethod, quickFallbackOnly: false);
            }

            Dictionary<ResourceKey, ObjectsFactory.Pools.AssetPoolData>? dict = __instance.PoolsDictionary;
            if (dict != null)
            {
                foreach (ObjectsFactory.Pools.AssetPoolData? data in dict.Values)
                {
                    if (data == null)
                        continue;

                    SafeCancel(data.CancellationSource);

                    Task<IAssetPool>? task = data.Source?.Task;
                    if (task != null && task.IsCompleted && !task.IsCanceled && !task.IsFaulted)
                    {
                        IAssetPool? pool = task.Result;
                        if (pool != null)
                            SafeDisposePoolInstance(pool, disposeMethod, quickFallbackOnly: false);
                    }

                    SafeReleaseToken(data);
                }

                dict.Clear();
            }

            if (__instance.ParentTransform != null)
            {
                UnityEngine.Object.DestroyImmediate(__instance.ParentTransform.gameObject);
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(PoolsDisposePrefix));
            return true;
        }
    }

    /// <summary>
    /// Defense-in-depth before <c>WeaponPrefab.ReturnToPool()</c> (covers <c>WeaponPrefab</c>,
    /// <c>UsableHandsPrefab</c>, and <c>GrenadePrefab</c>) pushes an active-in-pool hands prefab to
    /// <c>UNSEEN_PLACE = (0, -9999, 0)</c>. Strips any leftover <c>Joint</c> (<c>SpringJoint</c>/<c>FixedJoint</c>),
    /// <c>Rigidbody</c>, or <c>CommonTransportee</c> dynamically added by <c>Player.DropItemDead</c> /
    /// <c>CorpseRagdoll.AttachWeapon</c>, immediately detaching <c>connectedBody</c> and unregistering the rigidbody
    /// from <c>PhysicsExtensions.UpdateController</c> so no 10 km spring tension can ever yank a corpse.
    /// Zero-allocation on the normal path when no corpse physics components are present.
    /// </summary>
    private static void WeaponPrefabReturnToPoolPrefix(WeaponPrefab __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || __instance == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        try
        {
            GameObject? go = __instance.gameObject;
            if (go == null)
                return;

            bool hadJoint = false;
            bool hadTransportee = false;
            bool hadUnregisteredRb = false;

            ScratchWeaponJoints.Clear();
            try
            {
                go.GetComponents(ScratchWeaponJoints);
                for (int i = 0; i < ScratchWeaponJoints.Count; i++)
                {
                    Joint? joint = ScratchWeaponJoints[i];
                    if (joint == null)
                        continue;

                    // Detach and DestroyImmediate before Rigidbody destruction so PhysX permits immediate
                    // Rigidbody removal and no 10 km spring force can fire before end-of-frame.
                    joint.connectedBody = null;
                    UnityEngine.Object.DestroyImmediate(joint);
                    hadJoint = true;
                }
            }
            finally
            {
                ScratchWeaponJoints.Clear();
            }

            Rigidbody? rb = go.GetComponent<Rigidbody>();
            if (rb != null)
            {
                bool wasRegisteredLootRb = __instance.RegisteredComponentsToClean != null
                    && __instance.RegisteredComponentsToClean.Remove(rb);
                rb.isKinematic = true;
                UnsupportAllRigidbodyEntries(rb);
                // DestroyImmediate prevents same-frame LIFO pool reuse (e.g. discarding a corpse's in-hand
                // weapon) from handing a deferred-Destroy Rigidbody to LootItem.CreateLootWithRigidbody.
                UnityEngine.Object.DestroyImmediate(rb);
                if (go.GetComponent<Rigidbody>() != null)
                    UnityEngine.Object.Destroy(rb);
                if (!wasRegisteredLootRb)
                    hadUnregisteredRb = true;
            }

            ScratchWeaponTransportees.Clear();
            try
            {
                Transform rootTransform = __instance.transform;
                go.GetComponentsInChildren(includeInactive: true, ScratchWeaponTransportees);
                for (int i = 0; i < ScratchWeaponTransportees.Count; i++)
                {
                    CommonTransportee? transportee = ScratchWeaponTransportees[i];
                    if (transportee != null && ReferenceEquals(transportee.ParentTransform, rootTransform))
                    {
                        UnityEngine.Object.DestroyImmediate(transportee);
                        hadTransportee = true;
                    }
                }
            }
            finally
            {
                ScratchWeaponTransportees.Clear();
            }

            if (hadJoint || hadTransportee || hadUnregisteredRb)
            {
                int count = Interlocked.Increment(ref _strippedPooledWeaponPhysics);
                if (Settings.DetailedPatchLogging.Value && (count <= 5 || (count & 31) == 0))
                {
                    _log?.LogInfo(
                        $"[AssetPoolFixes] WeaponPrefab.ReturnToPool: stripped leftover corpse physics from '{__instance.Name}' before pooling (total={count}).");
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(WeaponPrefabReturnToPoolPrefix));
        }
    }

    private static void UnsupportAllRigidbodyEntries(Rigidbody rb)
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

        for (int i = 0; i < matches; i++)
            PhysicsExtensions.UpdateController.UnsupportRigidbody(rb);
    }

    private static bool AssetPoolObjectReturnToPoolPrefix(
        AssetPoolObject __instance,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (__instance == null)
            return true;

        bool flushAll = RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FlushItemPoolsOnRaidExit);
        bool fixLeaks = RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks);
        if (!flushAll && !fixLeaks)
            return true;

        try
        {
            IAssetPool? parent = __instance._assetsPoolParent;
            ReturnToPoolAction action = AssetPoolPolicy.ClassifyReturnToPool(
                isStub: __instance.IsStub,
                hasPoolParent: parent != null,
                isPoolDisposed: parent != null && parent.IsDisposed,
                isAlreadyDestroyed: __instance._isDestroyedByAssetPool);

            if (action == ReturnToPoolAction.RunVanilla)
                return true;

            if (action == ReturnToPoolAction.SkipAlreadyDestroying)
                return false;

            // Mark before recursing into children to break cycles and guard against duplicate same-frame calls.
            __instance._isDestroyedByAssetPool = true;

            UnityEngine.GameObject? go = __instance.gameObject;
            if (go != null)
            {
                // Rescue nested child pool objects whose own pools are still alive, and clean up disposed/stub
                // children without DestroyImmediate (safe during UnloadRaidScenes / OnDestroy and subclass overrides).
                AssetPoolObject.ClearChildren(go, __instance, immediate: false);
            }

            List<IPoolComponent>? components = __instance.Components;
            if (components != null)
            {
                for (int i = 0; i < components.Count; i++)
                {
                    IPoolComponent? comp = components[i];
                    if (comp == null || (comp is UnityEngine.Object unityObj && unityObj == null))
                        continue;

                    try
                    {
                        comp.OnReturnToPool(__instance);
                        comp.enabled = false;
                    }
                    catch
                    {
                        // Teardown isolation: one broken pool component must not leak ContainerCollectionView or GameObject.
                    }
                }
            }

            __instance.RegisteredComponentsToClean?.Clear();
            __instance.RegisteredCollidersToDisable?.Clear();
            __instance.DisposeContainerCollectionView();

            if (go != null)
            {
                go.SetActive(false);
                UnityEngine.Object.Destroy(go);
            }

            int count = Interlocked.Increment(ref _destroyedOrphanedPoolObjects);
            if (Settings.DetailedPatchLogging.Value && (count == 1 || (count & 63) == 0))
            {
                _log?.LogInfo(
                    $"[AssetPoolFixes] ReturnToPool: cleanly destroyed orphaned object '{__instance.Name}' after pool disposal (total={count}).");
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(
                flushAll ? Settings.FlushItemPoolsOnRaidExit : Settings.FixAssetPoolLeaks,
                ex,
                nameof(AssetPoolObjectReturnToPoolPrefix));
            return true;
        }
    }

    private static bool SafeRemovePool(ObjectsFactory.Pools pools, ResourceKey key, bool quickDispose)
    {
        Dictionary<ResourceKey, ObjectsFactory.Pools.AssetPoolData> dict = pools.PoolsDictionary;
        if (!dict.TryGetValue(key, out ObjectsFactory.Pools.AssetPoolData? data))
            return false;

        dict.Remove(key);
        if (data == null)
            return true;

        SafeCancel(data.CancellationSource);

        Task<IAssetPool>? task = data.Source?.Task;
        IAssetPool? pool = null;
        bool hasCompletedValidPool = false;
        if (task != null && task.IsCompleted && !task.IsCanceled && !task.IsFaulted)
        {
            pool = task.Result;
            hasCompletedValidPool = pool != null;
        }

        PoolDisposeMode mode = AssetPoolPolicy.ChoosePoolDisposeMode(
            hasCompletedValidPool,
            isAlreadyDisposed: pool != null && pool.IsDisposed,
            quickDispose,
            hasParentObject: pool != null && pool.ParentObject != null);

        if (pool != null)
        {
            try
            {
                if (mode == PoolDisposeMode.QuickDispose)
                    pool.QuickDispose();
                else if (mode == PoolDisposeMode.FullDispose)
                    pool.Dispose();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[AssetPoolFixes] SafeRemovePool({key.path}) dispose failed ({mode}): {ex.Message}");
            }
        }

        SafeReleaseToken(data);
        return true;
    }

    private static void SafeDisposePoolInstance(IAssetPool pool, Action<IAssetPool>? disposeMethod, bool quickFallbackOnly)
    {
        PoolDisposeMode mode = AssetPoolPolicy.ChoosePoolDisposeMode(
            hasCompletedValidPool: true,
            isAlreadyDisposed: pool.IsDisposed,
            quickDispose: quickFallbackOnly || disposeMethod == null,
            hasParentObject: pool.ParentObject != null);

        if (mode == PoolDisposeMode.Skip)
            return;

        try
        {
            if (mode == PoolDisposeMode.QuickDispose)
                pool.QuickDispose();
            else
                disposeMethod!(pool);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] SafeDisposePoolInstance({pool.PoolShortName}) failed ({mode}): {ex.Message}");
        }
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try
        {
            if (!cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] CancellationTokenSource.Cancel failed: {ex.Message}");
        }
    }

    private static void SafeReleaseToken(ObjectsFactory.Pools.AssetPoolData data)
    {
        DependencyGraph<IEasyBundle>.Token? token = data.BundleToken;
        if (token == null)
            return;

        data.BundleToken = null;
        if (token._released)
            return;

        try
        {
            token.Release();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] BundleToken.Release failed: {ex.Message}");
        }
    }

    private static bool HasUncanceledActiveInit(ObjectsFactory.Pools target)
    {
        lock (ActiveInitLock)
        {
            PruneCompletedInitLoopsLocked();
            for (int i = 0; i < ActiveInitLoops.Count; i++)
            {
                ActiveInitLoop entry = ActiveInitLoops[i];
                if (entry.PoolsRef.TryGetTarget(out ObjectsFactory.Pools? owner)
                    && ReferenceEquals(owner, target)
                    && !entry.Task.IsCompleted
                    && !entry.CancellationToken.IsCancellationRequested)
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static void PruneCompletedInitLoops()
    {
        lock (ActiveInitLock)
        {
            PruneCompletedInitLoopsLocked();
        }
    }

    private static void PruneCompletedInitLoopsLocked()
    {
        for (int i = ActiveInitLoops.Count - 1; i >= 0; i--)
        {
            ActiveInitLoop entry = ActiveInitLoops[i];
            if (entry.Task.IsCompleted || !entry.PoolsRef.TryGetTarget(out _))
                ActiveInitLoops.RemoveAt(i);
        }
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName, int priority = Priority.Normal)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}");
        var hm = new HarmonyMethod(typeof(AssetPoolFixes), prefixName) { priority = priority };
        harmony.Patch(target, prefix: hm);
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {postfixName}");
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(AssetPoolFixes), postfixName));
    }

    // -------------------------------------------------------------------------
    // 1A. PlayerBody.SlotView bundle token lifecycle tracking
    // -------------------------------------------------------------------------

    private static bool SlotViewCreateItemAsyncPrefix(
        PlayerBody.SlotView __instance,
        Item? item,
        ref Task __result,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (!_initialized
            || __instance == null
            || item == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return true;
        }

        __result = CreateSlotViewItemTrackedAsync(__instance, item);
        return false;
    }

    private static async Task CreateSlotViewItemTrackedAsync(PlayerBody.SlotView slotView, Item item)
    {
        // Cancel any prior uncanceled CTS if a caller invoked LoadItem/CreateItemAsync directly without CancelCreating.
        SafeCancel(slotView._cancellationTokenSource);
        CancellationTokenSource cts = new();
        slotView._cancellationTokenSource = cts;
        CancellationToken ct = cts.Token;

        DependencyGraph<IEasyBundle>.Token? bundleToken = null;
        bool promoted = false;
        try
        {
            bundleToken = item.GetAllBundleTokens();
            await EasyAssetsExtensions.WaitForAllBundlesJob(bundleToken, EmptyAction, ct);
            if (ct.IsCancellationRequested || slotView._playerBody == null)
                return;

            ObjectsFactory? factory = Singleton<ObjectsFactory>.Instance;
            if (factory == null)
                return;

            GameObject? result = await factory.CreateItemAsync(
                item,
                ECameraType.Default,
                null,
                isAnimated: false,
                JobYieldPriority.General,
                ct);

            if (ReferenceEquals(slotView._cancellationTokenSource, cts))
                slotView._cancellationTokenSource = null;

            if (ct.IsCancellationRequested || slotView._playerBody == null)
            {
                if (result != null)
                    AssetPoolObject.ReturnToPool(result);
                return;
            }

            // ObjectsFactory links PoolsCategory.Raid cancellation into CreateItemAsync, so result can be
            // null at raid exit even before SlotView's local CTS is canceled.
            if (result == null)
                return;

            OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token> holder = SlotViewTokens.GetOrCreateValue(slotView);
            DependencyGraph<IEasyBundle>.Token? previousToken = holder.BeginSwapDetach();
            try
            {
                slotView.DestroyCurrentModel();
                // Commit BEFORE CreateAndParent so synchronous re-entrant DestroyCurrentModel/Dispose or
                // reload callbacks inside CreateAndParent (or third-party postfixes) see and detach/displace
                // bundleToken cleanly instead of racing with a post-CreateAndParent commit.
                DependencyGraph<IEasyBundle>.Token? displaced = holder.CommitActive(bundleToken);
                promoted = true;
                SafeReleaseTrackedToken(displaced, ref _releasedSlotViewTokens, "SlotView.SwapDisplaced");

                slotView.CreateAndParent(slotView._playerBody, result);
            }
            catch
            {
                // If CreateAndParent threw before assigning _model, roll back our commit (only if still
                // holding bundleToken) so outer finally releases it. If _model was already assigned, leave
                // bundleToken committed so textures stay alive until DestroyCurrentModel/Dispose.
                if (promoted && slotView._model == null && holder.TryDetachIfSame(bundleToken))
                {
                    promoted = false;
                }
                throw;
            }
            finally
            {
                SafeReleaseTrackedToken(previousToken, ref _releasedSlotViewTokens, "SlotView.SwapPrevious");
            }
        }
        finally
        {
            if (ReferenceEquals(slotView._cancellationTokenSource, cts))
                slotView._cancellationTokenSource = null;
            if (!promoted)
                SafeReleaseTrackedToken(bundleToken, ref _releasedSlotViewTokens, "SlotView.Aborted");
        }
    }

    private static void SlotViewDestroyCurrentModelPostfix(PlayerBody.SlotView? __instance)
    {
        // Unconditionally release any token we previously tracked, even if FixAssetPoolLeaks or the
        // A/B kill switch was turned off mid-raid.
        ReleaseSlotViewTrackedToken(__instance, "SlotView.DestroyCurrentModel");
    }

    private static void SlotViewDisposePostfix(PlayerBody.SlotView? __instance)
    {
        ReleaseSlotViewTrackedToken(__instance, "SlotView.Dispose");
    }

    private static void PlayerBodyOnDestroyPostfix(PlayerBody? __instance)
    {
        if (__instance == null || __instance.SlotViews == null)
            return;

        try
        {
            foreach (PlayerBody.SlotView? slotView in __instance.SlotViews.GetValuesEnumerator())
            {
                if (slotView == null)
                    continue;

                // Cancel any in-flight CreateItemAsync before releasing tracked tokens so an async load
                // cannot resume after OnDestroy and strand both a GameObject and a bundle token.
                SafeCancel(slotView._cancellationTokenSource);
                slotView._cancellationTokenSource = null;
                ReleaseSlotViewTrackedToken(slotView, "PlayerBody.OnDestroy");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] PlayerBody.OnDestroy token sweep failed: {ex.Message}");
        }
    }

    private static void ReleaseSlotViewTrackedToken(PlayerBody.SlotView? slotView, string site)
    {
        if (slotView == null)
            return;

        if (!SlotViewTokens.TryGetValue(slotView, out OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>? holder))
            return;

        DependencyGraph<IEasyBundle>.Token? active = holder.DetachActive();
        SafeReleaseTrackedToken(active, ref _releasedSlotViewTokens, site);
    }

    // -------------------------------------------------------------------------
    // 1B. HideoutAreaStashController.SpawnNewItem + Dispose + StashItemModel lifecycle
    // -------------------------------------------------------------------------

    /// <summary>
    /// Attached to newly created active <c>ModelPivot</c> GameObjects BEFORE <c>StashItemModel.Init</c>
    /// deactivates them, forcing synchronous Awake() so Unity guarantees <c>OnDestroy()</c> runs on
    /// scene unload or direct <c>Object.Destroy</c> (covering <c>_transferredItems</c> overwrites and
    /// <c>HideoutCustomizationController</c> posters/statuettes that bypass <c>StashItemModel.Dispose()</c>).
    /// </summary>
    private sealed class StashItemModelTokenReleaser : MonoBehaviour
    {
        internal StashItemModel? Model;

        private void OnDestroy()
        {
            StashItemModel? model = Model;
            Model = null;
            ReleaseStashItemModelToken(model, "StashItemModel.OnDestroy");
        }
    }

    private static bool HideoutSpawnNewItemPrefix(
        HideoutAreaStashController __instance,
        Item? item,
        CancellationTokenSource? updateCancellationToken,
        ref Task<StashItemModel?> __result,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (!_initialized
            || __instance == null
            || item == null
            || item is InventoryEquipment
            || updateCancellationToken == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return true;
        }

        __result = SpawnHideoutItemTrackedAsync(__instance, item, updateCancellationToken);
        return false;
    }

    private static void HideoutStashControllerDisposePostfix(HideoutAreaStashController? __instance)
    {
        if (__instance == null)
            return;

        // Cancel only _updateCancellationToken (never _cancellationToken, because HideoutRepresentation.SetHideoutData
        // calls Dispose() and reuses the same controller without Init()).
        SafeCancel(__instance._updateCancellationToken);
    }

    private static async Task<StashItemModel?> SpawnHideoutItemTrackedAsync(
        HideoutAreaStashController controller,
        Item item,
        CancellationTokenSource updateCancellationToken)
    {
        if (controller.TryGetRecentlyTransferredModel(item, out StashItemModel transferred))
            return transferred;

        DependencyGraph<IEasyBundle>.Token? bundleToken = null;
        bool promoted = false;
        try
        {
            bundleToken = item.GetAllBundleTokens();
            await EasyAssetsExtensions.WaitForAllBundlesJob(bundleToken, EmptyAction);
            if (updateCancellationToken.IsCancellationRequested)
                return null;

            ObjectsFactory? factory = Singleton<ObjectsFactory>.Instance;
            if (factory == null)
                return null;

            GameObject? gameObject = await factory.CreateItemAsync(
                item,
                ECameraType.Default,
                null,
                isAnimated: false,
                JobYieldPriority.General);
            if (updateCancellationToken.IsCancellationRequested || gameObject == null)
            {
                if (gameObject != null)
                    AssetPoolObject.ReturnToPool(gameObject);
                return null;
            }

            gameObject.transform.position = Vector3.zero;
            controller.DeActivateUnusedComponents(gameObject);

            GameObject pivotGo = new("ModelPivot");
            StashItemModel stashItemModel = item is IWeapon
                ? controller._areaType != EAreaType.CircleOfCultists
                    ? pivotGo.AddComponent<StashWeaponItemModel>()
                    : pivotGo.AddComponent<CircleOfCultistsStashWeaponItemModel>()
                : item is Flyer
                    ? pivotGo.AddComponent<PosterStashItemModel>()
                    : pivotGo.AddComponent<StashItemModel>();

            // Attach releaser while pivotGo is still active (before Init() calls SetActive(false)) so
            // Unity invokes Awake() synchronously and guarantees OnDestroy() fires even if never reactivated.
            StashItemModelTokenReleaser releaser = pivotGo.AddComponent<StashItemModelTokenReleaser>();
            releaser.Model = stashItemModel;

            stashItemModel.Init(gameObject);

            OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token> holder = StashItemModelTokens.GetOrCreateValue(stashItemModel);
            DependencyGraph<IEasyBundle>.Token? displaced = holder.CommitActive(bundleToken);
            promoted = true;
            SafeReleaseTrackedToken(displaced, ref _releasedHideoutTokens, "Hideout.Displaced");
            return stashItemModel;
        }
        finally
        {
            if (!promoted)
                SafeReleaseTrackedToken(bundleToken, ref _releasedHideoutTokens, "Hideout.Aborted");
        }
    }

    private static void StashItemModelDisposePostfix(StashItemModel? __instance)
    {
        ReleaseStashItemModelToken(__instance, "StashItemModel.Dispose");
    }

    private static void ReleaseStashItemModelToken(StashItemModel? model, string site)
    {
        if (model == null)
            return;

        if (!StashItemModelTokens.TryGetValue(model, out OwnedTokenSlot<DependencyGraph<IEasyBundle>.Token>? holder))
            return;

        DependencyGraph<IEasyBundle>.Token? active = holder.DetachActive();
        SafeReleaseTrackedToken(active, ref _releasedHideoutTokens, site);
    }

    // -------------------------------------------------------------------------
    // 1C. WeaponPreview cancel & close/destroy token leaks
    // -------------------------------------------------------------------------

    private static void WeaponPreviewSetupIlManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.DeclaredMethod(typeof(AssetPoolFixes), nameof(WaitForWeaponPreviewBundles))
            ?? throw new MissingMethodException(nameof(AssetPoolFixes), nameof(WaitForWeaponPreviewBundles));
        int replaced = AssetPoolIlPatcher.ReplaceSingleTokenWaitForAllBundlesCalls(il, replacement);
        _weaponPreviewIlMatched = replaced == 1;
    }

    private static async void WaitForWeaponPreviewBundles(
        DependencyGraph<IEasyBundle>.Token? bundles,
        Action? onFinished,
        CancellationToken cancellationToken = default,
        IProgress<float>? progress = null)
    {
        if (!_initialized
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            EasyAssetsExtensions.WaitForAllBundles(bundles, onFinished, cancellationToken, progress);
            return;
        }

        if (bundles == null)
            return;

        bool handedOff = false;
        try
        {
            await EasyAssetsExtensions.LoadBundles(bundles);
            if (!cancellationToken.IsCancellationRequested && onFinished != null)
            {
                handedOff = true;
                try
                {
                    onFinished.Invoke();
                }
                finally
                {
                    // If a third-party prefix on CG_SetupItemPreview.method_1 skipped original or threw before
                    // assigning _objectTokens, WeaponPreview never took ownership - release safely in outer finally.
                    if (onFinished.Target is WeaponPreview.CG_SetupItemPreview closure && closure.weaponPreview_0 != null)
                    {
                        WeaponPreview wp = closure.weaponPreview_0;
                        if (!ReferenceEquals(wp._objectTokens, bundles) && !ReferenceEquals(wp._previousTokens, bundles))
                            handedOff = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!handedOff)
            {
                _log?.LogWarning($"[AssetPoolFixes] WeaponPreview WaitForAllBundles failed: {ex.Message}");
            }
            else
            {
                throw;
            }
        }
        finally
        {
            if (!handedOff)
                SafeReleaseTrackedToken(bundles, ref _releasedWeaponPreviewTokens, "WeaponPreview.Canceled");
        }
    }

    private static void WeaponPreviewSetupItemPreviewPostfix(WeaponPreview? __instance, Item? item, bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || __instance == null
            || item != null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        // Vanilla SetupItemPreview(null) (called by Hide()/OnDisable()) releases _previousTokens and
        // destroys the preview object, but forgets to release _objectTokens.
        ReleaseWeaponPreviewFieldTokens(__instance, includeCancel: false, "WeaponPreview.Hide");
    }

    private static void WeaponPreviewOnDestroyPostfix(WeaponPreview? __instance)
    {
        if (!_initialized
            || __instance == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        ReleaseWeaponPreviewFieldTokens(__instance, includeCancel: true, "WeaponPreview.OnDestroy");
    }

    private static void ReleaseWeaponPreviewFieldTokens(WeaponPreview preview, bool includeCancel, string site)
    {
        try
        {
            if (includeCancel)
            {
                SafeCancel(preview._unsubscribe);
                preview._unsubscribe = null;
            }

            DependencyGraph<IEasyBundle>.Token? prev = preview._previousTokens;
            if (prev != null)
            {
                preview._previousTokens = null;
                SafeReleaseTrackedToken(prev, ref _releasedWeaponPreviewTokens, site + ".Previous");
            }

            DependencyGraph<IEasyBundle>.Token? cur = preview._objectTokens;
            if (cur != null)
            {
                preview._objectTokens = null;
                SafeReleaseTrackedToken(cur, ref _releasedWeaponPreviewTokens, site + ".Current");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] {site} token release failed: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // 1D. DependencyGraph<IEasyBundle>.TokenContainer.ReleaseInternal (gshared-safe)
    // -------------------------------------------------------------------------

    private static bool TokenContainerReleaseInternalPrefix(object? __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (!_initialized
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return true;
        }

        // Mono gshared guard: TestLoadable also instantiates DependencyGraph<T>.TokenContainer.
        if (__instance is not DependencyGraph<IEasyBundle>.TokenContainer container)
            return true;

        try
        {
            Dictionary<string, DependencyGraph<IEasyBundle>.Token>? dict = container.TokenDict;
            if (dict == null || dict.Count == 0)
                return false;

            foreach (DependencyGraph<IEasyBundle>.Token? child in dict.Values)
            {
                if (AssetPoolPolicy.ShouldReleaseTokenContainerChild(child != null, child != null && child._released))
                {
                    try
                    {
                        child!.Release();
                        int count = Interlocked.Increment(ref _releasedContainerChildTokens);
                        if (Settings.DetailedPatchLogging.Value && (count <= 5 || (count & 63) == 0))
                        {
                            _log?.LogInfo(
                                $"[AssetPoolFixes] TokenContainer.ReleaseInternal: released child token (total={count}).");
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.LogWarning($"[AssetPoolFixes] TokenContainer child Release failed: {ex.Message}");
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAssetPoolLeaks, ex, nameof(TokenContainerReleaseInternalPrefix));
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 1E. ItemIconCreator.RenderModel fault-path token release
    // -------------------------------------------------------------------------

    private static void ItemIconRenderModelCatchManipulator(ILContext il)
    {
        MethodInfo helper = AccessTools.DeclaredMethod(typeof(AssetPoolFixes), nameof(ReleaseFaultedIconRenderToken))
            ?? throw new MissingMethodException(nameof(AssetPoolFixes), nameof(ReleaseFaultedIconRenderToken));
        _iconRenderCatchIlMatched = AssetPoolIlPatcher.InjectAsyncCatchTokenRelease(
            il,
            helper,
            _iconRenderTokenField,
            requiredTokenTypeFullName: null,
            out _iconRenderCatchFailureReason);
    }

    private static void ReleaseFaultedIconRenderToken(DependencyGraph<IEasyBundle>.Token? token)
    {
        if (!_initialized
            || token == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        SafeReleaseTrackedToken(token, ref _releasedFaultedIconTokens, "ItemIconCreator.RenderModel(fault)");
    }

    // -------------------------------------------------------------------------
    // 2. DLSSWrapper.OnDestroy() RenderTexture, Mesh, and CommandBuffer cleanup
    // -------------------------------------------------------------------------

    private static void DlssWrapperOnDestroyPostfix(DLSSWrapper? __instance)
    {
        if (!_initialized
            || __instance == null
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks))
        {
            return;
        }

        try
        {
            int freed = 0;
            if (_dlssTextureBuffer != null)
                freed += DestroyDlssRenderTexture(ref _dlssTextureBuffer(__instance));
            if (_dlssSrcCopyUav != null)
                freed += DestroyDlssRenderTexture(ref _dlssSrcCopyUav(__instance));
            if (_dlssMotionVectorsCopy != null)
                freed += DestroyDlssRenderTexture(ref _dlssMotionVectorsCopy(__instance));
            if (_dlssDepthCopy != null)
                freed += DestroyDlssRenderTexture(ref _dlssDepthCopy(__instance));

            if (_dlssMesh != null)
            {
                Mesh? mesh = _dlssMesh(__instance);
                _dlssMesh(__instance) = null;
                if (mesh != null)
                {
                    UnityEngine.Object.DestroyImmediate(mesh);
                    freed++;
                }
            }

            if (_dlssCmdBufEvaluate != null)
            {
                CommandBuffer? cb = _dlssCmdBufEvaluate(__instance);
                _dlssCmdBufEvaluate(__instance) = null;
                if (cb != null)
                {
                    cb.Dispose();
                    freed++;
                }
            }

            if (_dlssCmdBufCopy != null)
            {
                CommandBuffer? cb = _dlssCmdBufCopy(__instance);
                _dlssCmdBufCopy(__instance) = null;
                if (cb != null)
                {
                    cb.Dispose();
                    freed++;
                }
            }

            if (_dlssHandle != null)
                _dlssHandle(__instance) = -1;
            if (_dlssCreatedBuffers != null)
                _dlssCreatedBuffers(__instance) = false;
            if (_dlssSrcCopyUavPtr != null)
                _dlssSrcCopyUavPtr(__instance) = IntPtr.Zero;
            if (_dlssMotionVectorsCopyPtr != null)
                _dlssMotionVectorsCopyPtr(__instance) = IntPtr.Zero;
            if (_dlssDepthCopyPtr != null)
                _dlssDepthCopyPtr(__instance) = IntPtr.Zero;
            if (_dlssTextureBufferPtr != null)
                _dlssTextureBufferPtr(__instance) = IntPtr.Zero;

            if (freed > 0)
            {
                int total = Interlocked.Add(ref _releasedDlssResources, freed);
                if (Settings.DetailedPatchLogging.Value)
                {
                    _log?.LogInfo(
                        $"[AssetPoolFixes] DLSSWrapper.OnDestroy: released {freed} leaked DLSS GPU/RT/CB resource(s) (session total={total}).");
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] DLSSWrapper.OnDestroy cleanup failed: {ex.Message}");
        }
    }

    private static int DestroyDlssRenderTexture(ref RenderTexture? rt)
    {
        RenderTexture? current = rt;
        rt = null;
        if (current == null)
            return 0;

        if (RenderTexture.active == current)
            RenderTexture.active = null;
        if (current.IsCreated())
            current.Release();
        UnityEngine.Object.DestroyImmediate(current);
        return 1;
    }

    private static void SafeReleaseTrackedToken(
        DependencyGraph<IEasyBundle>.Token? token,
        ref int counter,
        string site)
    {
        if (token == null || token._released)
            return;

        try
        {
            token.Release();
            int count = Interlocked.Increment(ref counter);
            if (Settings.DetailedPatchLogging.Value && (count <= 5 || (count & 63) == 0))
            {
                _log?.LogInfo($"[AssetPoolFixes] {site}: released bundle token (total={count}).");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[AssetPoolFixes] {site} token Release failed: {ex.Message}");
        }
    }
}
