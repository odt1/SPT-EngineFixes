using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Diz.DependencyManager;
using Diz.Jobs;
using Diz.Resources;
using EFT;
using EFT.AssetsManager;
using EFT.Interactive;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room fixes for EFT.ObjectsFactory.Pools bundle refcount leaks, orphaned incomplete/faulted
/// pool entries, leaked PlayerZombieAssetPool instances, Pools.Dispose() double-dispose/NRE bugs,
/// and cross-raid DontDestroy Item/Ammo pool retention bloat.
/// Safe and active on solo SPT, FIKA Host/Client, and FIKA Headless.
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

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static int _releasedDuplicateTokens;
    private static int _destroyedOrphanedPoolObjects;
    private static int _strippedPooledWeaponPhysics;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;
        _releasedDuplicateTokens = 0;
        _destroyedOrphanedPoolObjects = 0;
        _strippedPooledWeaponPhysics = 0;

        InstallPatches(harmony);

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo("[AssetPoolFixes] Initialized ObjectsFactory.Pools leak and cross-raid cleanup hooks.");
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
        _releasedDuplicateTokens = 0;
        _destroyedOrphanedPoolObjects = 0;
        _strippedPooledWeaponPhysics = 0;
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
}
