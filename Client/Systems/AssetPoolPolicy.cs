using System;

namespace EngineFixes.Systems;

internal enum AddTokenAction
{
    AssignIncoming = 0,
    RepairNullEntryAndAssign = 1,
    KeepExisting = 2,
    ReleaseIncomingAndKeepExisting = 3,
}

internal enum UnloadLeftoverAction
{
    Keep = 0,
    RemoveKeyOnly = 1,
    CancelReleaseAndRemove = 2,
    SafeQuickDisposeAndRemove = 3,
}

internal enum PoolDisposeMode
{
    Skip = 0,
    QuickDispose = 1,
    FullDispose = 2,
}

internal enum ReturnToPoolAction
{
    RunVanilla = 0,
    SkipAlreadyDestroying = 1,
    CleanupAndDestroy = 2,
}

/// <summary>
/// Pure C# (zero-Unity) decision helpers for EFT.ObjectsFactory.Pools leak and cross-raid
/// retention fixes, compiled directly into both ODT-EngineFixes and EngineFixes.Tests.
/// </summary>
internal static class AssetPoolPolicy
{
    /// <summary>
    /// Decides how ObjectsFactory.Pools.AddToken should handle an incoming DependencyGraph token.
    /// Prevents concurrent LoadBundlesAndCreatePools calls from overwriting a live BundleToken
    /// without releasing the redundant token's refcount, and refuses to clobber a live token with
    /// null or an already-released token.
    /// </summary>
    public static AddTokenAction DecideAddToken(
        bool entryExists,
        bool entryIsNull,
        bool existingTokenAlive,
        bool incomingTokenPresent,
        bool incomingTokenReleased,
        bool sameTokenReference)
    {
        if (!entryExists)
            return AddTokenAction.AssignIncoming;

        if (entryIsNull)
            return AddTokenAction.RepairNullEntryAndAssign;

        if (!existingTokenAlive)
            return AddTokenAction.AssignIncoming;

        if (sameTokenReference || !incomingTokenPresent || incomingTokenReleased)
            return AddTokenAction.KeepExisting;

        return AddTokenAction.ReleaseIncomingAndKeepExisting;
    }

    /// <summary>
    /// Classifies an entry remaining in PoolsDictionary immediately after vanilla UnloadPools().
    /// Entries with Source == null are only removed when no uncanceled InitAndFillPools loop is
    /// still active on the same Pools instance (avoiding KeyNotFoundException on PoolsDictionary[key]).
    /// Entries whose Source.Task is incomplete, canceled, or faulted are always orphaned because
    /// AssetPool&lt;T&gt;.Create calls SetResult synchronously before its first await.
    /// </summary>
    public static UnloadLeftoverAction ClassifyUnloadLeftover(
        bool dataIsNull,
        bool hasSource,
        bool taskCompleted,
        bool taskCanceled,
        bool taskFaulted,
        bool dontDestroy,
        bool hasUncanceledActiveInit)
    {
        if (dataIsNull)
            return UnloadLeftoverAction.RemoveKeyOnly;

        if (!hasSource)
            return hasUncanceledActiveInit
                ? UnloadLeftoverAction.Keep
                : UnloadLeftoverAction.CancelReleaseAndRemove;

        if (!taskCompleted || taskCanceled || taskFaulted)
            return UnloadLeftoverAction.CancelReleaseAndRemove;

        return dontDestroy
            ? UnloadLeftoverAction.Keep
            : UnloadLeftoverAction.SafeQuickDisposeAndRemove;
    }

    /// <summary>
    /// Computes the effective raid-age threshold for ObjectsFactory.Pools.UnloadUselessPools.
    /// Vanilla passes diff = 1 (retaining DontDestroy Item/Ammo pools across two full subsequent raids).
    /// When flushOnRaidExit is enabled, lowers diff to -1 so DontDestroy Item/Ammo pools are evicted
    /// cleanly at raid exit instead of accumulating across back-to-back raids.
    /// </summary>
    public static int GetEffectiveRetentionDiff(int vanillaDiff, bool flushOnRaidExit)
    {
        if (!flushOnRaidExit)
            return vanillaDiff;

        return vanillaDiff < -1 ? vanillaDiff : -1;
    }

    /// <summary>
    /// Overflow-safe eviction predicate matching vanilla (currentRaidNumber - lastRaidUseNumber &gt; diff).
    /// </summary>
    public static bool ShouldEvictDontDestroyPool(int currentRaidNumber, int lastRaidUseNumber, int effectiveDiff)
    {
        long delta = (long)currentRaidNumber - lastRaidUseNumber;
        return delta > effectiveDiff;
    }

    /// <summary>
    /// Chooses a crash-safe dispose mode for an IAssetPool.
    /// Guards against ObjectDisposedException on already-disposed pools and NullReferenceException in
    /// AbstractAssetsPool.Dispose() when ParentObject was never initialized (e.g. canceled after SetResult
    /// before RunInitialStageBody created ParentObject).
    /// </summary>
    public static PoolDisposeMode ChoosePoolDisposeMode(
        bool hasCompletedValidPool,
        bool isAlreadyDisposed,
        bool quickDispose,
        bool hasParentObject)
    {
        if (!hasCompletedValidPool || isAlreadyDisposed)
            return PoolDisposeMode.Skip;

        if (quickDispose || !hasParentObject)
            return PoolDisposeMode.QuickDispose;

        return PoolDisposeMode.FullDispose;
    }

    /// <summary>
    /// Decides how AssetPoolObject.ReturnToPool() should handle an object whose parent pool has
    /// already been disposed (for example, raid-scene item objects torn down during UnloadRaidScenes
    /// after FlushItemPoolsOnRaidExit evicted their DontDestroy pool at GameWorld.Dispose()).
    /// Prevents EFT's error log spam and destroys orphaned DontDestroyOnLoad GameObjects cleanly.
    /// </summary>
    public static ReturnToPoolAction ClassifyReturnToPool(
        bool isStub,
        bool hasPoolParent,
        bool isPoolDisposed,
        bool isAlreadyDestroyed)
    {
        if (isStub || !hasPoolParent || !isPoolDisposed)
            return ReturnToPoolAction.RunVanilla;

        if (isAlreadyDestroyed)
            return ReturnToPoolAction.SkipAlreadyDestroying;

        return ReturnToPoolAction.CleanupAndDestroy;
    }

    /// <summary>
    /// Decides whether a child token inside <c>DependencyGraph&lt;T&gt;.TokenContainer.ReleaseInternal()</c>
    /// should be released. Vanilla EFT checks <c>x.Active</c> (<c>!Finished &amp;&amp; !_released</c>),
    /// which skips and leaks every already-loaded (<c>Finished == true</c>) child token whenever a
    /// container (such as <c>ObjectsFactory.LoadBundlesAndCreatePools</c>'s <c>RetainSeparateTask</c>)
    /// is released or canceled mid-load.
    /// </summary>
    public static bool ShouldReleaseTokenContainerChild(bool childPresent, bool childReleased)
    {
        return childPresent && !childReleased;
    }
}

/// <summary>
/// Pure C# lifecycle owner for a single active bundle token bound to a view or spawned model
/// (such as <c>PlayerBody.SlotView</c> or Hideout <c>StashItemModel</c>).
/// Supports overlap-safe swaps where a newly retained token keeps shared bundles pinned across
/// <c>DestroyCurrentModel()</c> / <c>CreateAndParent()</c> before the previous token is released.
/// Thread-safe and zero-Unity so it can be verified directly in offline unit tests.
/// </summary>
internal sealed class OwnedTokenSlot<TToken> where TToken : class
{
    private readonly object _sync = new();
    private TToken? _active;

    public bool HasActive
    {
        get
        {
            lock (_sync)
                return _active != null;
        }
    }

    /// <summary>
    /// Detaches and returns the currently active token prior to swapping models.
    /// Leaving the slot empty during <c>DestroyCurrentModel()</c> ensures teardown postfixes do not
    /// prematurely release either the previous token (held by the caller until swap finishes) or
    /// the incoming token (not yet committed).
    /// </summary>
    public TToken? BeginSwapDetach()
    {
        lock (_sync)
        {
            TToken? prev = _active;
            _active = null;
            return prev;
        }
    }

    /// <summary>
    /// Commits <paramref name="newToken"/> as the active token and returns any unexpectedly
    /// displaced token (for example, if a re-entrant call populated the slot mid-swap) so the
    /// caller can release it without ever leaking a reference.
    /// </summary>
    public TToken? CommitActive(TToken? newToken)
    {
        lock (_sync)
        {
            TToken? displaced = _active;
            if (ReferenceEquals(displaced, newToken))
                return null;
            _active = newToken;
            return displaced;
        }
    }

    /// <summary>
    /// Unconditionally detaches and returns any currently active token for teardown release
    /// (<c>DestroyCurrentModel</c>, <c>Dispose</c>, <c>OnDestroy</c>), regardless of feature toggles.
    /// </summary>
    public TToken? DetachActive()
    {
        lock (_sync)
        {
            TToken? active = _active;
            _active = null;
            return active;
        }
    }

    /// <summary>
    /// Atomically detaches the active token only if it is still reference-equal to <paramref name="expected"/>.
    /// Used on exception rollback after committing a token before <c>CreateAndParent</c>: if a re-entrant
    /// callback already replaced or detached the token, this leaves the newer state untouched and returns false.
    /// </summary>
    public bool TryDetachIfSame(TToken? expected)
    {
        if (expected == null)
            return false;

        lock (_sync)
        {
            if (!ReferenceEquals(_active, expected))
                return false;
            _active = null;
            return true;
        }
    }
}
