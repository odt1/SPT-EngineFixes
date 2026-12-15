using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using Diz.Binding;
using Diz.LanguageExtensions;
using EFT;
using EFT.HandBook;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.Trading;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UI.DragAndDrop.ItemViews;
using UnityEngine;

namespace EngineFixes.Systems;

// Menu, stash, trader, flea, and inventory UI performance optimizations (Wave 7A + Wave 7B):
//
// 1. FastMongoIdParse:
//    - MongoID(string) ctor + ConvertTimeStamp + ConvertCounter: parses 24-char strict hex inline
//      with zero Substring allocations and zero Convert.ToUInt32/ToUInt64 ParseNumbers work.
//    - ItemTemplate.IsChildOf(string): checks Parent == null first, parses parentTemplateId ONCE
//      before the ancestor loop instead of re-parsing (MongoID)parentTemplateId on every hop.
//    - GlobalConfiguration.TraderSettings.HandbookEntities.Contains(ItemTemplate): caches
//      HashSet<MongoID> via ConditionalWeakTable and compares parent._id directly against Categories.
//
// 2. FastItemDeserializer:
//    - ItemDeserializer.CreateItem(Item, UnparsedData): walks JObject.Properties() directly,
//      hoists GetTypeMetaInfo once per item, indexes JsonPropertyAttribute aliases in O(1),
//      and borrows re-entrancy-safe [ThreadStatic] JsonSerializers.
//    - JsonExtensions.ParseJsonTo(UnparsedData, Type, object, JsonConverter[]): populates directly
//      via JToken.CreateReader() + borrowed [ThreadStatic] EftJsonConverters JsonSerializer.
//
// 3. FastWishlistEvents:
//    - Replaces WishlistManager's O(N^2) MulticastDelegate Combine/Remove churn across
//      OnAddInWishlist / OnRemoveFromWishlist / OnChangeGroup with O(1) FastDelegateList hubs keyed
//      via ConditionalWeakTable<WishlistManager, WishlistHub> with full toggle-/Hideout-drain safety.
//
// 4. FastHandbookLookup:
//    - BaseHandbook<HandbookNode>.IsChildOf(string, string): Mono gshared-safe prefix taking
//      `object? __instance` and guarding `__instance is Handbook`. Avoids GetParents() iterator
//      allocations and caches RootNode fallback lookups per AllNodes/RootNode snapshot.
//    - Handbook.CreateNodeTree(HandbookData[], bool, bool): replaces vanilla's O(N^2) reverse
//      `dictionary.ElementAt(num)` loop (~32M enumerator + write-barrier steps on modded installs),
//      recursive LINQ `GetChildCount`, `Flatten().Any()`, and redundant `CacheParentsAndDepth()`
//      walks with an O(N) exact-parity builder.
//
// 5. FastFilterPanel:
//    - FilterPanel.FilterItemByType(Item, Type[]): direct loop backed by [ThreadStatic]
//      Type.IsAssignableFrom pair cache.
//    - FilterPanel.RegisterItem / UnregisterItem / SetFilterTabAlpha (exact typeof(FilterPanel))
//      and HandbookFilterPanel.SetFilterTabAlpha / SetBarterAlpha with cached category index and
//      redundant FilterTab.SetInteractable guards (including cached ButtonFeedback state).
//
// 6. TrimTradingItemViewRebuilds:
//    - TradingItemView.SetPrice / UpdateInfo / SetCountValue / SetContainerCanvasGroup and
//      WishlistGridView.SetElementsActive: eliminates redundant SetActive flips, Binding.Combine
//      allocations, SelectMany/All LINQ, and unchanged CanvasGroup/TMP/SetNativeSize writes.
//
// 7. FastCompoundExtraSize (Wave 7B):
//    - CompoundItem.CalculateExtraSize: re-entrancy-safe [ThreadStatic] List<Item> LIFO traversal
//      with cached concrete ContainerCollection subclass dispatch and zero-alloc Slot/Grid/StackSlot
//      iteration (100% compatible with postfixes such as ozen.Foldables).
//
// 8. FastUiBindableEvents (Wave 7B):
//    - O(1) lazy-promoting Single-Bridge-Delegate FastDelegateList hubs stored directly in the
//      private backing field (zero ConditionalWeakTable ephemerons, 100% immune to Mono JIT
//      inlining of tiny Invoke/Dispose methods and async ResolutionChangedHandler, zero allocation
//      for 0/1-subscriber events) across 5 non-generic single-invoke UI/inventory events:
//      BindableEvent.Event_0, UICanvasScalerController.OnResolutionChanged,
//      ItemController.ExamineEvent, SelectionContextWrapper.OnItemSelected, ItemContext.OnDisposed.
internal static class MenuUiOpt
{
    private const int MaxTypePairCacheEntries = 8192;
    private const int MaxHandbookMissCacheEntries = 4096;
    private const int MaxHandbookTraversalNodes = 65536;

    private delegate void SetMongoIdFieldsFn(ref MongoID id, uint timeStamp, ulong counter, string stringId);
    private delegate void GridItemViewUpdateInfoFn(GridItemView view);

    private enum ContainerDispatchKind : byte
    {
        Fallback = 0,
        CompoundItem = 1,
        Weapon = 2,
        Launcher = 3,
        Magazine = 4,
        CylinderMagazine = 5,
        AmmoBox = 6,
        SortingTable = 7,
    }

    internal static long MongoIdFastParses, HandbookEntitiesFastHits, ItemDeserFastCalls;
    internal static long WishlistSubOps, HandbookLookupsFast, HandbookTreesBuiltFast, FilterPanelFastOps, TradingUiTrims;
    internal static long CompoundExtraSizeFastCalls, UiBindableEventOps;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;

    // Generation counter bumped in OnRaidEnd()/Shutdown() to drop transient TLS caches cleanly.
    private static volatile int _cacheGen;

    // 1. FastMongoIdParse
    private static SetMongoIdFieldsFn? _setMongoIdFields;
    private static readonly object NewIdCounterLock = new();
    private static ConditionalWeakTable<GlobalConfiguration.TraderSettings.HandbookEntities, HandbookEntitiesCache> _entitiesCache = new();

    private sealed class HandbookEntitiesCache
    {
        public readonly MongoID[]? ItemsArray;
        public readonly HashSet<MongoID>? ItemsSet;
        public readonly MongoID[]? CategoriesArray;
        public readonly HashSet<MongoID>? CategoriesSet;
        public readonly bool CategoriesHaveEmptyString;

        public HandbookEntitiesCache(IEnumerable<MongoID>? items, IEnumerable<MongoID>? categories)
        {
            if (items is MongoID[] ia)
            {
                ItemsArray = ia;
                if (ia.Length > 8)
                {
                    var hs = new HashSet<MongoID>(ia.Length);
                    for (var i = 0; i < ia.Length; i++) hs.Add(ia[i]);
                    ItemsSet = hs;
                }
            }

            if (categories is MongoID[] ca)
            {
                CategoriesArray = ca;
                var hasEmpty = false;
                HashSet<MongoID>? hs = ca.Length > 4 ? new HashSet<MongoID>(ca.Length) : null;
                for (var i = 0; i < ca.Length; i++)
                {
                    var c = ca[i];
                    if (string.IsNullOrEmpty(c._stringID)) hasEmpty = true;
                    hs?.Add(c);
                }

                CategoriesSet = hs;
                CategoriesHaveEmptyString = hasEmpty;
            }
        }
    }

    // 2. FastItemDeserializer
    private static ConditionalWeakTable<ItemDeserializer.TypeMetaInfo, Dictionary<string, ItemDeserializer.AbstractMemberMetaInfo>> _memberMapCache = new();
    private static AccessTools.FieldRef<JsonSerializer, IReferenceResolver?>? _jsonSerRefResolver;
    private static AccessTools.FieldRef<JsonSerializer, JsonConverterCollection?>? _jsonSerConverters;

    [ThreadStatic] private static Func<JsonSerializerSettings>? _tlsDefaultSettings;
    [ThreadStatic] private static JsonSerializer? _tlsDefaultSerializer;
    [ThreadStatic] private static int _tlsDefaultConvertersCount;
    [ThreadStatic] private static JsonSerializer? _tlsEftSerializer;
    [ThreadStatic] private static int _tlsEftConvertersCount;
    [ThreadStatic] private static JsonSerializerSettings? _tlsEftSettingsRef;
    [ThreadStatic] private static int _tlsEftSettingsConvertersCount;

    // 3. FastWishlistEvents
    private const int SlotAdd = 0;
    private const int SlotRemove = 1;
    private const int SlotChange = 2;

    private static readonly ConditionalWeakTable<WishlistManager, WishlistHub> _wishlistHubs = new();

    private sealed class WishlistHub
    {
        public readonly FastDelegateList<Action<MongoID, EWishlistGroup>> OnAdd = new();
        public readonly FastDelegateList<Action<MongoID, EWishlistGroup>> OnRemove = new();
        public readonly FastDelegateList<Action<MongoID, EWishlistGroup>> OnChange = new();

        public FastDelegateList<Action<MongoID, EWishlistGroup>> Get(int slot) => slot switch
        {
            SlotAdd => OnAdd,
            SlotRemove => OnRemove,
            _ => OnChange,
        };
    }

    // 4. FastHandbookLookup
    private static ConditionalWeakTable<Handbook, HandbookLookupCache> _handbookCache = new();

    private sealed class HandbookLookupCache
    {
        public readonly object Sync = new();
        public Dictionary<string, HandbookNode>? LastAllNodes;
        public int LastAllNodesCount = -1;
        public int LastRootChildrenCount = -1;
        public readonly Dictionary<string, HandbookNode?> RootLookup = new();
        public readonly List<HandbookNode> WorkStack = new(64);
    }

    // 5. FastFilterPanel
    private readonly struct TypePair : IEquatable<TypePair>
    {
        public readonly Type BaseType;
        public readonly Type DerivedType;

        public TypePair(Type baseType, Type derivedType)
        {
            BaseType = baseType;
            DerivedType = derivedType;
        }

        public bool Equals(TypePair other) =>
            ReferenceEquals(BaseType, other.BaseType) && ReferenceEquals(DerivedType, other.DerivedType);

        public override bool Equals(object? obj) => obj is TypePair other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return (RuntimeHelpers.GetHashCode(BaseType) * 397) ^ RuntimeHelpers.GetHashCode(DerivedType);
            }
        }
    }

    [ThreadStatic] private static Dictionary<TypePair, bool>? _tlsAssignableCache;
    [ThreadStatic] private static int _tlsAssignableGen;

    private static FilterPanel.FilterRule[]? _filterRules;
    private static AccessTools.FieldRef<FilterPanel, HashSet<Item>>? _filterPanelItems;
    private static AccessTools.FieldRef<FilterPanel, Dictionary<FilterPanel.EFilterItemType, FilterTab>>? _filterPanelTabs;
    private static AccessTools.FieldRef<HandbookFilterPanel, Handbook>? _hbPanelHandbook;
    private static AccessTools.FieldRef<HandbookFilterPanel, List<HandbookNode>>? _hbPanelNodes;
    private static AccessTools.FieldRef<HandbookFilterPanel, Dictionary<string, HashSet<Item>>>? _hbPanelCategories;
    private static AccessTools.FieldRef<HandbookFilterPanel, int>? _hbPanelBarterIndex;
    private static ConditionalWeakTable<HandbookFilterPanel, HandbookPanelCache> _hbPanelCache = new();
    private static ConditionalWeakTable<FilterTab, ButtonFeedbackBox> _filterTabFeedback = new();

    private sealed class ButtonFeedbackBox
    {
        public ButtonFeedback? Feedback;
        public bool Resolved;
    }

    private sealed class HandbookPanelCache
    {
        public List<HandbookNode>? LastNodes;
        public int LastCount = -1;
        public readonly Dictionary<string, int> CategoryToIndex = new();
    }

    // 6. TrimTradingItemViewRebuilds
    private static AccessTools.FieldRef<ItemView, ItemRotation>? _itemViewRotation;
    private static AccessTools.FieldRef<TradingItemView, bool>? _tradingModSlotView;
    private static AccessTools.FieldRef<TradingItemView, BindableState<bool>>? _tradingIsBeingSold;
    private static AccessTools.FieldRef<TradingItemView, BindableState<bool>>? _tradingHasNoScheme;
    private static AccessTools.FieldRef<TradingItemView, BindableState<bool>>? _tradingOutOfStock;
    private static AccessTools.FieldRef<TradingItemView, BindableState<bool>>? _tradingPriceTooLow;
    private static GridItemViewUpdateInfoFn? _callGridItemViewUpdateInfo;

    // 7. FastCompoundExtraSize (Wave 7B)
    [ThreadStatic] private static List<Item>? _extraSizeStack;
    private static readonly ConcurrentDictionary<Type, ContainerDispatchKind> _containerKindCache = new();

    // 8. FastUiBindableEvents (Wave 7B)
    private interface IEventHub<TDelegate> where TDelegate : Delegate
    {
        FastDelegateList<TDelegate> List { get; }
        TDelegate Bridge { get; }
    }

    private sealed class ActionEventHub : IEventHub<Action>
    {
        public FastDelegateList<Action> List { get; } = new(4);
        public Action Bridge { get; }

        public ActionEventHub()
        {
            Bridge = Dispatch;
        }

        private void Dispatch()
        {
            var snapshot = List.SnapshotImmutable();
            if (snapshot == null) return;
            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Invoke();
            }
        }
    }

    private sealed class Action1EventHub<T1> : IEventHub<Action<T1>>
    {
        public FastDelegateList<Action<T1>> List { get; } = new(4);
        public Action<T1> Bridge { get; }

        public Action1EventHub()
        {
            Bridge = Dispatch;
        }

        private void Dispatch(T1 arg1)
        {
            var snapshot = List.SnapshotImmutable();
            if (snapshot == null) return;
            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Invoke(arg1);
            }
        }
    }

    private sealed class Action2EventHub<T1, T2> : IEventHub<Action<T1, T2>>
    {
        public FastDelegateList<Action<T1, T2>> List { get; } = new(4);
        public Action<T1, T2> Bridge { get; }

        public Action2EventHub()
        {
            Bridge = Dispatch;
        }

        private void Dispatch(T1 arg1, T2 arg2)
        {
            var snapshot = List.SnapshotImmutable();
            if (snapshot == null) return;
            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Invoke(arg1, arg2);
            }
        }
    }

    private static readonly Func<IEventHub<Action>> CreateActionHub = static () => new ActionEventHub();
    private static readonly Func<IEventHub<Action<ExamineItemEventArgs>>> CreateExamineHub = static () => new Action1EventHub<ExamineItemEventArgs>();
    private static readonly Func<IEventHub<Action<Item, bool>>> CreateSelectionHub = static () => new Action2EventHub<Item, bool>();

    private static volatile bool _uiBindableEventsRemoveFailed;
    private static AccessTools.FieldRef<BindableEvent, Action>? _bindableEventField;
    private static AccessTools.FieldRef<Action>? _resChangedField;
    private static AccessTools.FieldRef<ItemController, Action<ExamineItemEventArgs>>? _examineEventField;
    private static AccessTools.FieldRef<InventorySelectableItemContext.SelectionContextWrapper, Action<Item, bool>>? _selectionEventField;
    private static AccessTools.FieldRef<ItemContext, Action>? _itemContextDisposedField;

    // Weak owner tracking so Shutdown() can cleanly detach every still-alive instance hub
    // and WishlistManager back onto vanilla multicast delegates on runtime unload.
    private sealed class WeakOwnerSet<TOwner> where TOwner : class
    {
        private readonly object _sync = new();
        private readonly List<WeakReference<TOwner>> _items = new();
        private int _addsSincePrune;

        public void Track(TOwner owner)
        {
            lock (_sync)
            {
                if (++_addsSincePrune >= 256)
                {
                    _addsSincePrune = 0;
                    for (int i = _items.Count - 1; i >= 0; i--)
                    {
                        if (!_items[i].TryGetTarget(out _))
                            _items.RemoveAt(i);
                    }
                }
                _items.Add(new WeakReference<TOwner>(owner));
            }
        }

        public List<TOwner> DrainLive()
        {
            var live = new List<TOwner>();
            lock (_sync)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].TryGetTarget(out var target) && target != null)
                        live.Add(target);
                }
                _items.Clear();
                _addsSincePrune = 0;
            }
            return live;
        }
    }

    private static readonly WeakOwnerSet<WishlistManager> _trackedWishlistManagers = new();
    private static readonly WeakOwnerSet<BindableEvent> _promotedBindables = new();
    private static readonly WeakOwnerSet<ItemController> _promotedItemControllers = new();
    private static readonly WeakOwnerSet<InventorySelectableItemContext.SelectionContextWrapper> _promotedSelectionWrappers = new();
    private static readonly WeakOwnerSet<ItemContext> _promotedItemContexts = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized) return;
        _log = log;
        _uiBindableEventsRemoveFailed = false;

        EnableMongoIdFastPath(harmony);
        EnableItemDeserializerFastPath(harmony);
        if (!RuntimeGate.IsHeadless)
        {
            EnableWishlistEventsFastPath(harmony);
            EnableHandbookLookupFastPath(harmony);
            EnableFilterPanelFastPath(harmony);
            EnableTradingUiTrimFastPath(harmony);
            EnableCompoundExtraSizeFastPath(harmony);
            EnableUiBindableEventsFastPath(harmony);
        }

        _initialized = true;
    }

    // Clears transient lookup caches (safe to call on raid transitions or setting toggles).
    // Intentionally preserves _wishlistHubs and active event backing hubs while patched so live
    // UI subscribers remain wired across transitions.
    public static void OnRaidEnd()
    {
        Interlocked.Increment(ref _cacheGen);
        _entitiesCache = new ConditionalWeakTable<GlobalConfiguration.TraderSettings.HandbookEntities, HandbookEntitiesCache>();
        _handbookCache = new ConditionalWeakTable<Handbook, HandbookLookupCache>();
        _hbPanelCache = new ConditionalWeakTable<HandbookFilterPanel, HandbookPanelCache>();
        _filterTabFeedback = new ConditionalWeakTable<FilterTab, ButtonFeedbackBox>();
        _memberMapCache = new ConditionalWeakTable<ItemDeserializer.TypeMetaInfo, Dictionary<string, ItemDeserializer.AbstractMemberMetaInfo>>();
        _tlsDefaultSerializer = null;
        _tlsDefaultConvertersCount = 0;
        _tlsEftSerializer = null;
        _tlsEftConvertersCount = 0;
        _tlsDefaultSettings = null;
        _tlsEftSettingsRef = null;
        _tlsEftSettingsConvertersCount = 0;
        _extraSizeStack?.Clear();
    }

    public static void Shutdown()
    {
        _initialized = false;

        // Re-attach any live subscribers from static and instance hubs back onto vanilla
        // delegate fields so unloading never drops listeners or orphans bridge delegates.
        var resField = _resChangedField;
        if (resField != null)
        {
            try
            {
                DetachHubFromBacking(ref resField());
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[MenuUiOpt] failed to detach OnResolutionChanged hub on shutdown: {ex.Message}");
            }
        }

        DetachLiveInstanceHubs(_promotedBindables, _bindableEventField);
        DetachLiveInstanceHubs(_promotedItemControllers, _examineEventField);
        DetachLiveInstanceHubs(_promotedSelectionWrappers, _selectionEventField);
        DetachLiveInstanceHubs(_promotedItemContexts, _itemContextDisposedField);
        ReattachLiveWishlistManagers();

        _setMongoIdFields = null;
        _jsonSerRefResolver = null;
        _jsonSerConverters = null;
        _filterRules = null;
        _filterPanelItems = null;
        _filterPanelTabs = null;
        _hbPanelHandbook = null;
        _hbPanelNodes = null;
        _hbPanelCategories = null;
        _hbPanelBarterIndex = null;
        _itemViewRotation = null;
        _tradingModSlotView = null;
        _tradingIsBeingSold = null;
        _tradingHasNoScheme = null;
        _tradingOutOfStock = null;
        _tradingPriceTooLow = null;
        _callGridItemViewUpdateInfo = null;
        _bindableEventField = null;
        _resChangedField = null;
        _examineEventField = null;
        _selectionEventField = null;
        _itemContextDisposedField = null;
        _containerKindCache.Clear();
        _log = null;

        OnRaidEnd();
    }

    // -------------------------------------------------------------------------
    // 1. FastMongoIdParse
    // -------------------------------------------------------------------------

    private static void EnableMongoIdFastPath(Harmony harmony)
    {
        try
        {
            var fTimeStamp = AccessTools.Field(typeof(MongoID), nameof(MongoID._timeStamp));
            var fCounter = AccessTools.Field(typeof(MongoID), nameof(MongoID._counter));
            var fStringId = AccessTools.Field(typeof(MongoID), nameof(MongoID._stringID));
            if (fTimeStamp == null || fCounter == null || fStringId == null)
            {
                _log?.LogWarning("[MenuUiOpt] MongoID fields missing, skipping FastMongoIdParse");
                return;
            }

            // MongoID is a readonly struct in C# metadata; emit stfld directly on ref MongoID.
            var dm = new DynamicMethod(
                "EngineFixes_SetMongoIdFields",
                typeof(void),
                new[] { typeof(MongoID).MakeByRefType(), typeof(uint), typeof(ulong), typeof(string) },
                typeof(MenuUiOpt).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, fTimeStamp);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, fCounter);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, fStringId);
            il.Emit(OpCodes.Ret);
            _setMongoIdFields = (SetMongoIdFieldsFn)dm.CreateDelegate(typeof(SetMongoIdFieldsFn));

            var ctor = AccessTools.Constructor(typeof(MongoID), new[] { typeof(string) });
            var mTs = AccessTools.Method(typeof(MongoID), nameof(MongoID.ConvertTimeStamp), new[] { typeof(string) });
            var mCnt = AccessTools.Method(typeof(MongoID), nameof(MongoID.ConvertCounter), new[] { typeof(string) });
            var mIsChild = AccessTools.Method(typeof(ItemTemplate), nameof(ItemTemplate.IsChildOf), new[] { typeof(string) });
            var mContains = AccessTools.Method(typeof(GlobalConfiguration.TraderSettings.HandbookEntities), nameof(GlobalConfiguration.TraderSettings.HandbookEntities.Contains), new[] { typeof(ItemTemplate) });

            if (ctor != null)
                harmony.Patch(ctor, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(MongoIdStringCtorPrefix))));
            if (mTs != null)
                harmony.Patch(mTs, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(MongoIdConvertTimeStampPrefix))));
            if (mCnt != null)
                harmony.Patch(mCnt, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(MongoIdConvertCounterPrefix))));
            if (mIsChild != null)
                harmony.Patch(mIsChild, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ItemTemplateIsChildOfPrefix))));
            if (mContains != null)
                harmony.Patch(mContains, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(HandbookEntitiesContainsPrefix))));
        }
        catch (Exception ex)
        {
            _setMongoIdFields = null;
            _log?.LogWarning($"[MenuUiOpt] FastMongoIdParse skipped: {ex.Message}");
        }
    }

    private static bool MongoIdStringCtorPrefix(ref MongoID __instance, string id)
    {
        if (!_initialized || !RuntimeGate.GateFastMongoIdParse || id == null || id.Length != 24) return true;
        var setter = _setMongoIdFields;
        if (setter == null) return true;

        try
        {
            if (!HexParse.TryParseHexUInt32(id, 0, 8, out var ts) ||
                !HexParse.TryParseHexUInt64(id, 8, 16, out var counter))
            {
                return true;
            }

            setter(ref __instance, ts, counter, id);
            if (MongoID._processId == (counter >> 24))
            {
                var val = (uint)(counter & 0xFFFFFFuL);
                lock (NewIdCounterLock)
                {
                    if (val > MongoID._newIdCounter) MongoID._newIdCounter = val;
                }
            }

            Interlocked.Increment(ref MongoIdFastParses);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastMongoIdParse, ex, "MongoID..ctor(string)");
            return true;
        }
    }

    private static bool MongoIdConvertTimeStampPrefix(string id, ref uint __result)
    {
        if (!_initialized || !RuntimeGate.GateFastMongoIdParse || id == null || id.Length < 8) return true;
        if (!HexParse.TryParseHexUInt32(id, 0, 8, out var ts)) return true;
        __result = ts;
        Interlocked.Increment(ref MongoIdFastParses);
        return false;
    }

    private static bool MongoIdConvertCounterPrefix(string id, ref ulong __result)
    {
        if (!_initialized || !RuntimeGate.GateFastMongoIdParse || id == null || id.Length < 24) return true;
        if (!HexParse.TryParseHexUInt64(id, 8, 16, out var counter)) return true;
        __result = counter;
        Interlocked.Increment(ref MongoIdFastParses);
        return false;
    }

    private static bool ItemTemplateIsChildOfPrefix(ItemTemplate __instance, string parentTemplateId, ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateFastMongoIdParse) return true;
        try
        {
            var parent = __instance.Parent;
            if (parent == null)
            {
                __result = false;
                return false;
            }

            if (parentTemplateId == null || parentTemplateId.Length != 24 ||
                !HexParse.TryParseHexUInt32(parentTemplateId, 0, 8, out var ts) ||
                !HexParse.TryParseHexUInt64(parentTemplateId, 8, 16, out var counter))
            {
                return true;
            }

            while (parent != null)
            {
                if (parent._id._timeStamp == ts && parent._id._counter == counter)
                {
                    __result = true;
                    return false;
                }
                parent = parent.Parent;
            }

            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastMongoIdParse, ex, "ItemTemplate.IsChildOf");
            return true;
        }
    }

    private static bool HandbookEntitiesContainsPrefix(
        GlobalConfiguration.TraderSettings.HandbookEntities __instance,
        ItemTemplate itemTemplate,
        ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateFastMongoIdParse || itemTemplate == null) return true;
        try
        {
            var id = itemTemplate._id;
            var items = __instance.Items;
            var categories = __instance.Categories;
            if (items == null || categories == null) return true;

            var itemsArr = items as MongoID[];
            var categoriesArr = categories as MongoID[];
            HandbookEntitiesCache? cache = null;
            if (itemsArr != null || categoriesArr != null)
            {
                var table = _entitiesCache;
                if (!table.TryGetValue(__instance, out cache)
                    || !ReferenceEquals(cache.ItemsArray, itemsArr)
                    || !ReferenceEquals(cache.CategoriesArray, categoriesArr))
                {
                    cache = new HandbookEntitiesCache(itemsArr, categoriesArr);
                    table.AddOrUpdate(__instance, cache);
                }
            }

            // 1. Direct Items membership.
            if (cache?.ItemsSet != null)
            {
                if (cache.ItemsSet.Contains(id))
                {
                    __result = true;
                    Interlocked.Increment(ref HandbookEntitiesFastHits);
                    return false;
                }
            }
            else if (cache?.ItemsArray != null)
            {
                var arr = cache.ItemsArray;
                for (var i = 0; i < arr.Length; i++)
                {
                    if (arr[i] == id)
                    {
                        __result = true;
                        Interlocked.Increment(ref HandbookEntitiesFastHits);
                        return false;
                    }
                }
            }
            else if (items is HashSet<MongoID> itemSet)
            {
                if (itemSet.Contains(id))
                {
                    __result = true;
                    Interlocked.Increment(ref HandbookEntitiesFastHits);
                    return false;
                }
            }
            else if (items is List<MongoID> itemList)
            {
                for (var i = 0; i < itemList.Count; i++)
                {
                    if (itemList[i] == id)
                    {
                        __result = true;
                        Interlocked.Increment(ref HandbookEntitiesFastHits);
                        return false;
                    }
                }
            }
            else
            {
                foreach (var item in items)
                {
                    if (item == id)
                    {
                        __result = true;
                        Interlocked.Increment(ref HandbookEntitiesFastHits);
                        return false;
                    }
                }
            }

            // 2. Category ancestor check (no parent => IsChildOf is always false).
            var firstParent = itemTemplate.Parent;
            if (firstParent == null)
            {
                __result = false;
                Interlocked.Increment(ref HandbookEntitiesFastHits);
                return false;
            }

            if (cache?.CategoriesArray != null)
            {
                if (cache.CategoriesHaveEmptyString) return true;
                if (cache.CategoriesSet != null)
                {
                    for (var p = firstParent; p != null; p = p.Parent)
                    {
                        if (cache.CategoriesSet.Contains(p._id))
                        {
                            __result = true;
                            Interlocked.Increment(ref HandbookEntitiesFastHits);
                            return false;
                        }
                    }
                }
                else
                {
                    var arr = cache.CategoriesArray;
                    for (var p = firstParent; p != null; p = p.Parent)
                    {
                        var pid = p._id;
                        for (var i = 0; i < arr.Length; i++)
                        {
                            if (arr[i] == pid)
                            {
                                __result = true;
                                Interlocked.Increment(ref HandbookEntitiesFastHits);
                                return false;
                            }
                        }
                    }
                }

                __result = false;
                Interlocked.Increment(ref HandbookEntitiesFastHits);
                return false;
            }

            if (categories is List<MongoID> catList)
            {
                for (var i = 0; i < catList.Count; i++)
                {
                    var cat = catList[i];
                    if (string.IsNullOrEmpty(cat._stringID)) return true;
                    for (var p = firstParent; p != null; p = p.Parent)
                    {
                        if (p._id == cat)
                        {
                            __result = true;
                            Interlocked.Increment(ref HandbookEntitiesFastHits);
                            return false;
                        }
                    }
                }

                __result = false;
                Interlocked.Increment(ref HandbookEntitiesFastHits);
                return false;
            }

            foreach (var cat in categories)
            {
                if (string.IsNullOrEmpty(cat._stringID)) return true;
                for (var p = firstParent; p != null; p = p.Parent)
                {
                    if (p._id == cat)
                    {
                        __result = true;
                        Interlocked.Increment(ref HandbookEntitiesFastHits);
                        return false;
                    }
                }
            }

            __result = false;
            Interlocked.Increment(ref HandbookEntitiesFastHits);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastMongoIdParse, ex, "HandbookEntities.Contains");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 2. FastItemDeserializer
    // -------------------------------------------------------------------------

    private static void EnableItemDeserializerFastPath(Harmony harmony)
    {
        try
        {
            var fRefResolver = AccessTools.Field(typeof(JsonSerializer), "_referenceResolver");
            _jsonSerRefResolver = fRefResolver != null && typeof(IReferenceResolver).IsAssignableFrom(fRefResolver.FieldType)
                ? AccessTools.FieldRefAccess<JsonSerializer, IReferenceResolver?>(fRefResolver)
                : null;
            var fConverters = AccessTools.Field(typeof(JsonSerializer), "_converters");
            _jsonSerConverters = fConverters != null && fConverters.FieldType == typeof(JsonConverterCollection)
                ? AccessTools.FieldRefAccess<JsonSerializer, JsonConverterCollection?>(fConverters)
                : null;

            var mCreateItem = AccessTools.Method(typeof(ItemDeserializer), nameof(ItemDeserializer.CreateItem), new[] { typeof(Item), typeof(UnparsedData) });
            var mParseJsonTo = AccessTools.Method(typeof(JsonExtensions), nameof(JsonExtensions.ParseJsonTo), new[] { typeof(UnparsedData), typeof(Type), typeof(object), typeof(JsonConverter[]) });

            if (mCreateItem != null)
                harmony.Patch(mCreateItem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(CreateItemPrefix))));
            if (mParseJsonTo != null)
                harmony.Patch(mParseJsonTo, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ParseJsonToPopulatePrefix))));
        }
        catch (Exception ex)
        {
            _jsonSerRefResolver = null;
            _jsonSerConverters = null;
            _log?.LogWarning($"[MenuUiOpt] FastItemDeserializer skipped: {ex.Message}");
        }
    }

    private static Dictionary<string, ItemDeserializer.AbstractMemberMetaInfo> GetMemberLookup(ItemDeserializer.TypeMetaInfo meta)
    {
        var table = _memberMapCache;
        return table.GetValue(meta, static m =>
        {
            var fields = m._fieldInfos;
            var props = m._propertyInfos;
            var map = new Dictionary<string, ItemDeserializer.AbstractMemberMetaInfo>(fields.Count + props.Count + 8);

            // Exact vanilla GetMember precedence: _fieldInfos -> _propertyInfos ->
            // JsonPropertyAttribute on _fieldInfos.Values -> JsonPropertyAttribute on _propertyInfos.Values.
            foreach (var kv in fields)
            {
                map[kv.Key] = kv.Value;
            }

            foreach (var kv in props)
            {
                if (!map.ContainsKey(kv.Key)) map[kv.Key] = kv.Value;
            }

            foreach (var fi in fields.Values)
            {
                var pn = fi.JsonPropertyAttribute?.PropertyName;
                if (pn != null && !map.ContainsKey(pn)) map[pn] = fi;
            }

            foreach (var pi in props.Values)
            {
                var pn = pi.JsonPropertyAttribute?.PropertyName;
                if (pn != null && !map.ContainsKey(pn)) map[pn] = pi;
            }

            return map;
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSerializerConvertersCount(JsonSerializer ser)
    {
        var convRef = _jsonSerConverters;
        if (convRef != null)
            return convRef(ser)?.Count ?? 0;
        return ser.Converters.Count;
    }

    private static bool CanReuseSerializer(JsonSerializer s, int expectedConvertersCount)
    {
        var refResolverRef = _jsonSerRefResolver;
        if (refResolverRef == null || refResolverRef(s) != null)
            return false;

        return s.PreserveReferencesHandling == PreserveReferencesHandling.None
            && s.TraceWriter == null
            && GetSerializerConvertersCount(s) == expectedConvertersCount;
    }

    private static JsonSerializer BorrowDefaultSerializer(
        out int expectedConvertersCount,
        out Func<JsonSerializerSettings>? borrowedDefaultSettings)
    {
        var curDefault = JsonConvert.DefaultSettings;
        borrowedDefaultSettings = curDefault;
        if (!ReferenceEquals(_tlsDefaultSettings, curDefault))
        {
            _tlsDefaultSettings = curDefault;
            _tlsDefaultSerializer = null;
            _tlsDefaultConvertersCount = 0;
            _tlsEftSerializer = null;
            _tlsEftConvertersCount = 0;
            _tlsEftSettingsRef = null;
            _tlsEftSettingsConvertersCount = 0;
        }

        var ser = _tlsDefaultSerializer;
        if (ser != null)
        {
            _tlsDefaultSerializer = null;
            expectedConvertersCount = _tlsDefaultConvertersCount;
            return ser;
        }

        ser = JsonSerializer.CreateDefault();
        expectedConvertersCount = GetSerializerConvertersCount(ser);
        return ser;
    }

    private static void ReturnDefaultSerializer(
        JsonSerializer ser,
        int expectedConvertersCount,
        Func<JsonSerializerSettings>? borrowedDefaultSettings,
        bool faulted)
    {
        var curDefault = JsonConvert.DefaultSettings;
        if (!faulted
            && _tlsDefaultSerializer == null
            && ReferenceEquals(borrowedDefaultSettings, curDefault)
            && ReferenceEquals(_tlsDefaultSettings, curDefault)
            && CanReuseSerializer(ser, expectedConvertersCount))
        {
            _tlsDefaultSerializer = ser;
            _tlsDefaultConvertersCount = expectedConvertersCount;
        }
    }

    private static JsonSerializer BorrowEftSerializer(
        out int expectedConvertersCount,
        out Func<JsonSerializerSettings>? borrowedDefaultSettings,
        out JsonSerializerSettings? borrowedEftSettings,
        out int borrowedEftSettingsConvCount)
    {
        var curDefault = JsonConvert.DefaultSettings;
        var eftSettings = EftJsonConverters.SerializerSettings;
        var eftSettingsConvCount = eftSettings?.Converters?.Count ?? 0;
        borrowedDefaultSettings = curDefault;
        borrowedEftSettings = eftSettings;
        borrowedEftSettingsConvCount = eftSettingsConvCount;

        if (!ReferenceEquals(_tlsDefaultSettings, curDefault))
        {
            _tlsDefaultSettings = curDefault;
            _tlsDefaultSerializer = null;
            _tlsDefaultConvertersCount = 0;
            _tlsEftSerializer = null;
            _tlsEftConvertersCount = 0;
            _tlsEftSettingsRef = null;
            _tlsEftSettingsConvertersCount = 0;
        }
        else if (!ReferenceEquals(_tlsEftSettingsRef, eftSettings)
            || _tlsEftSettingsConvertersCount != eftSettingsConvCount)
        {
            _tlsEftSerializer = null;
            _tlsEftConvertersCount = 0;
            _tlsEftSettingsRef = eftSettings;
            _tlsEftSettingsConvertersCount = eftSettingsConvCount;
        }

        var ser = _tlsEftSerializer;
        if (ser != null)
        {
            _tlsEftSerializer = null;
            expectedConvertersCount = _tlsEftConvertersCount;
            return ser;
        }

        _tlsEftSettingsRef = eftSettings;
        _tlsEftSettingsConvertersCount = eftSettingsConvCount;
        ser = JsonSerializer.CreateDefault(eftSettings);
        expectedConvertersCount = GetSerializerConvertersCount(ser);
        return ser;
    }

    private static void ReturnEftSerializer(
        JsonSerializer ser,
        int expectedConvertersCount,
        Func<JsonSerializerSettings>? borrowedDefaultSettings,
        JsonSerializerSettings? borrowedEftSettings,
        int borrowedEftSettingsConvCount,
        bool faulted)
    {
        var curDefault = JsonConvert.DefaultSettings;
        var eftSettings = EftJsonConverters.SerializerSettings;
        var eftSettingsConvCount = eftSettings?.Converters?.Count ?? 0;
        if (!faulted
            && _tlsEftSerializer == null
            && ReferenceEquals(borrowedDefaultSettings, curDefault)
            && ReferenceEquals(_tlsDefaultSettings, curDefault)
            && ReferenceEquals(borrowedEftSettings, eftSettings)
            && ReferenceEquals(_tlsEftSettingsRef, eftSettings)
            && borrowedEftSettingsConvCount == eftSettingsConvCount
            && _tlsEftSettingsConvertersCount == eftSettingsConvCount
            && CanReuseSerializer(ser, expectedConvertersCount))
        {
            _tlsEftSerializer = ser;
            _tlsEftConvertersCount = expectedConvertersCount;
        }
    }

    private static void PopulateFromJToken(JToken token, object target)
    {
        var ser = BorrowEftSerializer(
            out var expectedConvertersCount,
            out var borrowedDefaultSettings,
            out var borrowedEftSettings,
            out var borrowedEftSettingsConvCount);
        var faulted = false;
        try
        {
            using var reader = token.CreateReader();
            ser.Populate(reader, target);
        }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            ReturnEftSerializer(
                ser,
                expectedConvertersCount,
                borrowedDefaultSettings,
                borrowedEftSettings,
                borrowedEftSettingsConvCount,
                faulted);
        }
    }

    private static object? DeserializeFromJToken(JToken token, Type targetType)
    {
        var ser = BorrowDefaultSerializer(out var expectedConvertersCount, out var borrowedDefaultSettings);
        var faulted = false;
        try
        {
            return token.ToObject(targetType, ser);
        }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            ReturnDefaultSerializer(ser, expectedConvertersCount, borrowedDefaultSettings, faulted);
        }
    }

    private static bool CreateItemPrefix(Item item, UnparsedData properties, ref Item __result)
    {
        if (!_initialized || !RuntimeGate.GateFastItemDeserializer || item == null || properties?.JToken is not JObject jObj) return true;

        try
        {
            var typeMetaInfo = ItemDeserializer.GetTypeMetaInfo(item.GetType());
            var memberMap = GetMemberLookup(typeMetaInfo);

            foreach (var prop in jObj.Properties())
            {
                var propName = prop.Name;
                if (!memberMap.TryGetValue(propName, out var member))
                {
                    Debug.LogWarning("No such field or property " + propName + " in " + typeMetaInfo.Name);
                    continue;
                }

                if (member.ComponentAtrributes.Length != 0)
                {
                    var value = member.GetValue(item);
                    if (value == null)
                    {
                        Debug.LogWarning($"Component {propName} has probably been removed from {item.TemplateId} ({typeMetaInfo.Name}), but still exists in item {item.Id}");
                    }
                    else
                    {
                        PopulateFromJToken(prop.Value, value);
                    }
                }
                else
                {
                    member.SetValue(item, DeserializeFromJToken(prop.Value, member.MemberType));
                }
            }
        }
        catch (Exception ex)
        {
            // Match vanilla ItemDeserializer.CreateItem: log malformed upd payloads and return item.
            Debug.LogError("Error while parsing item upd for " + item + ":\n" + ex);
        }

        Interlocked.Increment(ref ItemDeserFastCalls);
        __result = item;
        return false;
    }

    private static bool ParseJsonToPopulatePrefix(
        UnparsedData unparsedData,
        Type type,
        object existingObject,
        JsonConverter[]? converters,
        ref object __result)
    {
        if (!_initialized || !RuntimeGate.GateFastItemDeserializer || unparsedData?.JToken == null || existingObject == null) return true;
        if (converters != null && converters.Length > 0) return true;

        var token = unparsedData.JToken;
        if (token.Type != JTokenType.Object && token.Type != JTokenType.Array) return true;

        PopulateFromJToken(token, existingObject);
        Interlocked.Increment(ref ItemDeserFastCalls);
        __result = existingObject;
        return false;
    }

    // -------------------------------------------------------------------------
    // 3. FastWishlistEvents
    // -------------------------------------------------------------------------

    private static void EnableWishlistEventsFastPath(Harmony harmony)
    {
        try
        {
            var t = typeof(WishlistManager);
            var mAddAdd = AccessTools.Method(t, "add_" + nameof(WishlistManager.OnAddInWishlist));
            var mRemAdd = AccessTools.Method(t, "remove_" + nameof(WishlistManager.OnAddInWishlist));
            var mAddRem = AccessTools.Method(t, "add_" + nameof(WishlistManager.OnRemoveFromWishlist));
            var mRemRem = AccessTools.Method(t, "remove_" + nameof(WishlistManager.OnRemoveFromWishlist));
            var mAddChg = AccessTools.Method(t, "add_" + nameof(WishlistManager.OnChangeGroup));
            var mRemChg = AccessTools.Method(t, "remove_" + nameof(WishlistManager.OnChangeGroup));
            var mDoAdd = AccessTools.Method(t, nameof(WishlistManager.AddToWishlist), new[] { typeof(MongoID), typeof(EWishlistGroup), typeof(bool) });
            var mDoRem = AccessTools.Method(t, nameof(WishlistManager.RemoveFromWishlist), new[] { typeof(MongoID), typeof(bool) });
            var mDoChg = AccessTools.Method(t, nameof(WishlistManager.ChangeItemGroup), new[] { typeof(MongoID), typeof(EWishlistGroup), typeof(bool) });

            if (mAddAdd == null || mRemAdd == null || mAddRem == null || mRemRem == null
                || mAddChg == null || mRemChg == null || mDoAdd == null || mDoRem == null || mDoChg == null)
            {
                _log?.LogWarning("[MenuUiOpt] WishlistManager event/mutator members missing, skipping FastWishlistEvents");
                return;
            }

            harmony.Patch(mAddAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistAddAddPrefix))));
            harmony.Patch(mRemAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistRemAddPrefix))));
            harmony.Patch(mAddRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistAddRemPrefix))));
            harmony.Patch(mRemRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistRemRemPrefix))));
            harmony.Patch(mAddChg, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistAddChgPrefix))));
            harmony.Patch(mRemChg, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistRemChgPrefix))));

            harmony.Patch(mDoAdd, postfix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistAddPostfix))));
            harmony.Patch(mDoRem, postfix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistRemovePostfix))));
            harmony.Patch(mDoChg, postfix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistChangeGroupPostfix))));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] FastWishlistEvents skipped: {ex.Message}");
        }
    }

    private static bool WishlistSubscribe(WishlistManager manager, int slot, Action<MongoID, EWishlistGroup>? value)
    {
        if (!_initialized || !RuntimeGate.GateFastWishlistEvents) return true;
        if (value == null) return false;
        try
        {
            if (!_wishlistHubs.TryGetValue(manager, out var hub))
            {
                hub = _wishlistHubs.GetOrCreateValue(manager);
                _trackedWishlistManagers.Track(manager);
            }
            hub.Get(slot).Add(value);
            Interlocked.Increment(ref WishlistSubOps);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastWishlistEvents, ex, "WishlistManager.Subscribe");
            return true;
        }
    }

    // Always checks our hub even when GateFastWishlistEvents is false so views subscribed before a
    // toggle/Hideout transition still unsubscribe cleanly instead of leaking.
    private static bool WishlistUnsubscribe(WishlistManager manager, int slot, Action<MongoID, EWishlistGroup>? value)
    {
        if (!_initialized) return true;
        if (value == null) return !RuntimeGate.GateFastWishlistEvents;
        try
        {
            if (_wishlistHubs.TryGetValue(manager, out var hub) && hub.Get(slot).Remove(value))
            {
                Interlocked.Increment(ref WishlistSubOps);
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastWishlistEvents, ex, "WishlistManager.Unsubscribe");
        }

        return true;
    }

    private static void WishlistDispatch(WishlistManager manager, int slot, MongoID templateId, EWishlistGroup group)
    {
        if (!_wishlistHubs.TryGetValue(manager, out var hub)) return;
        var list = hub.Get(slot);
        if (!list.HasSubscribers) return;
        var snapshot = list.SnapshotImmutable();
        if (snapshot == null) return;
        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Invoke(templateId, group);
        }
    }

    private static bool WishlistAddAddPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistSubscribe(__instance, SlotAdd, value);

    private static bool WishlistRemAddPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistUnsubscribe(__instance, SlotAdd, value);

    private static bool WishlistAddRemPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistSubscribe(__instance, SlotRemove, value);

    private static bool WishlistRemRemPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistUnsubscribe(__instance, SlotRemove, value);

    private static bool WishlistAddChgPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistSubscribe(__instance, SlotChange, value);

    private static bool WishlistRemChgPrefix(WishlistManager __instance, Action<MongoID, EWishlistGroup>? value) =>
        WishlistUnsubscribe(__instance, SlotChange, value);

    private static void WishlistAddPostfix(
        WishlistManager __instance,
        MongoID templateId,
        EWishlistGroup groupType,
        bool simulate,
        OperationResult<AddToWishlistOperationResult> __result)
    {
        if (simulate || !__result.Succeeded) return;
        WishlistDispatch(__instance, SlotAdd, templateId, groupType);
    }

    private static void WishlistRemovePostfix(
        WishlistManager __instance,
        MongoID templateId,
        bool simulate,
        OperationResult<RemoveFromWishlistOperationResult> __result)
    {
        var val = __result.Value;
        if (simulate || !__result.Succeeded || val == null) return;
        WishlistDispatch(__instance, SlotRemove, templateId, val.GroupType);
    }

    private static void WishlistChangeGroupPostfix(
        WishlistManager __instance,
        MongoID templateId,
        EWishlistGroup groupType,
        bool simulate,
        OperationResult<ChangeWishlistItemCategoryOperationResult> __result)
    {
        if (simulate || !__result.Succeeded) return;
        WishlistDispatch(__instance, SlotChange, templateId, groupType);
    }

    // -------------------------------------------------------------------------
    // 4. FastHandbookLookup (Mono gshared-safe)
    // -------------------------------------------------------------------------

    private static void EnableHandbookLookupFastPath(Harmony harmony)
    {
        try
        {
            var mIsChildOf = AccessTools.Method(typeof(BaseHandbook<HandbookNode>), nameof(BaseHandbook<HandbookNode>.IsChildOf), new[] { typeof(string), typeof(string) });
            if (mIsChildOf == null)
            {
                _log?.LogWarning("[MenuUiOpt] BaseHandbook<HandbookNode>.IsChildOf not found, skipping FastHandbookLookup");
                return;
            }

            harmony.Patch(mIsChildOf, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(HandbookIsChildOfPrefix))));

            // Invalidate RootLookup when sub-category trees mutate without changing AllNodes.Count
            // or RootNode.ChildrenDict.Count (e.g., Handbook.Forget removing a child under a sub-category).
            var invalidatePostfix = new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(InvalidateHandbookLookupCache)));
            var mForget = AccessTools.Method(typeof(Handbook), nameof(Handbook.Forget), new[] { typeof(string) });
            if (mForget != null)
                harmony.Patch(mForget, postfix: invalidatePostfix);
            var mInsertInParent = AccessTools.Method(typeof(Handbook), nameof(Handbook.InsertInParent), new[] { typeof(HandbookNode), typeof(HandbookNode) });
            if (mInsertInParent != null)
                harmony.Patch(mInsertInParent, postfix: invalidatePostfix);
            var mUpdateCompletable = AccessTools.Method(typeof(Handbook), nameof(Handbook.UpdateCompletableCount), Type.EmptyTypes);
            if (mUpdateCompletable != null)
                harmony.Patch(mUpdateCompletable, postfix: invalidatePostfix);

            var mCreateNodeTree = AccessTools.Method(
                typeof(Handbook),
                nameof(Handbook.CreateNodeTree),
                new[] { typeof(HandbookData[]), typeof(bool), typeof(bool) });
            if (mCreateNodeTree != null)
            {
                harmony.Patch(
                    mCreateNodeTree,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(HandbookCreateNodeTreePrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] Handbook.CreateNodeTree(HandbookData[], bool, bool) not found; O(N) tree builder skipped");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] FastHandbookLookup skipped: {ex.Message}");
        }
    }

    private static void InvalidateHandbookLookupCache(Handbook? __instance)
    {
        if (__instance == null) return;
        var table = _handbookCache;
        if (!table.TryGetValue(__instance, out var cache)) return;
        lock (cache.Sync)
        {
            cache.RootLookup.Clear();
            cache.LastAllNodes = null;
            cache.LastAllNodesCount = -1;
            cache.LastRootChildrenCount = -1;
        }
    }

    // Takes `object? __instance` (NOT BaseHandbook<HandbookNode>) so if any mod defines another
    // reference-type BaseHandbook<T> sharing Mono's gshared body, it cleanly falls through.
    private static bool HandbookIsChildOfPrefix(object? __instance, string? testId, string? parentId, ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateFastHandbookLookup || __instance is not Handbook handbook || testId == null) return true;

        try
        {
            var allNodes = handbook.AllNodes;
            if (allNodes == null) return true;

            if (!allNodes.TryGetValue(testId, out var node))
            {
                var root = handbook.RootNode;
                if (root == null)
                {
                    __result = false;
                    Interlocked.Increment(ref HandbookLookupsFast);
                    return false;
                }

                var table = _handbookCache;
                var cache = table.GetOrCreateValue(handbook);
                lock (cache.Sync)
                {
                    var allCount = allNodes.Count;
                    var rootCount = root.ChildrenDict?.Count ?? 0;
                    if (!ReferenceEquals(cache.LastAllNodes, allNodes)
                        || cache.LastAllNodesCount != allCount
                        || cache.LastRootChildrenCount != rootCount)
                    {
                        cache.RootLookup.Clear();
                        cache.LastAllNodes = allNodes;
                        cache.LastAllNodesCount = allCount;
                        cache.LastRootChildrenCount = rootCount;
                    }

                    if (!cache.RootLookup.TryGetValue(testId, out node))
                    {
                        node = FindHandbookChildIterative(root, testId, cache.WorkStack);
                        if (cache.RootLookup.Count < MaxHandbookMissCacheEntries)
                        {
                            cache.RootLookup[testId] = node;
                        }
                    }
                }
            }

            if (node != null)
            {
                int depth = 0;
                for (var p = node.Parent; p != null && depth < 1024; p = p.Parent, depth++)
                {
                    if (p.Id == parentId)
                    {
                        __result = true;
                        Interlocked.Increment(ref HandbookLookupsFast);
                        return false;
                    }
                }
            }

            __result = false;
            Interlocked.Increment(ref HandbookLookupsFast);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastHandbookLookup, ex, "BaseHandbook.IsChildOf");
            return true;
        }
    }

    private static HandbookNode? FindHandbookChildIterative(HandbookNode root, string childId, List<HandbookNode> stack)
    {
        if (root.TryGetChildById(childId, out var direct)) return direct;
        var rootDict = root.ChildrenDict;
        if (rootDict == null || rootDict.Count == 0) return null;

        stack.Clear();
        try
        {
            foreach (var child in rootDict.Values)
            {
                if (child != null) stack.Add(child);
            }

            var visited = 0;
            while (stack.Count > 0)
            {
                if (++visited > MaxHandbookTraversalNodes)
                    return null;

                var last = stack.Count - 1;
                var cur = stack[last];
                stack.RemoveAt(last);

                if (cur.TryGetChildById(childId, out var found)) return found;
                var dict = cur.ChildrenDict;
                if (dict == null || dict.Count == 0) continue;

                foreach (var next in dict.Values)
                {
                    if (next != null)
                    {
                        if (stack.Count >= MaxHandbookTraversalNodes)
                            return null;
                        stack.Add(next);
                    }
                }
            }

            return null;
        }
        finally
        {
            stack.Clear();
        }
    }

    private static bool HandbookCreateNodeTreePrefix(
        Handbook? __instance,
        HandbookData[]? data,
        bool onlyKnown,
        bool setChildCount,
        ref Dictionary<string, HandbookNode>? __result,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (!_initialized || !RuntimeGate.GateFastHandbookLookup || __instance == null || data == null)
            return true;

        int savedNewNodesCount = __instance._newNodesCount;
        try
        {
            var dictionary = new Dictionary<string, HandbookNode>(data.Length);
            var orderedKeys = new string[data.Length];
            var orderedNodes = new HandbookNode[data.Length];
            int count = 0;

            for (int i = 0; i < data.Length; i++)
            {
                HandbookData cloned = data[i].Clone();
                if (onlyKnown && !__instance.IsDataKnown(cloned))
                    continue;

                var node = new HandbookNode { Data = cloned };
                string id = cloned.Id;
                // Vanilla ToDictionary throws ArgumentException on duplicate keys; let caller data bugs
                // fall through without permanently faulting FastHandbookLookup.
                if (dictionary.ContainsKey(id))
                    return true;
                dictionary.Add(id, node);
                orderedKeys[count] = id;
                orderedNodes[count] = node;
                count++;
            }

            HandbookTreeHelper.WireParentsReverse(
                dictionary,
                orderedKeys,
                orderedNodes,
                count,
                static n => n.Data.ParentId,
                static (parent, child) => parent.AddNodeInitial(child),
                static missingId => Debug.LogError("Node " + missingId + " have no parent."));

            Dictionary<MongoID, bool>? knownDict = __instance.dictionary_0;
            List<MongoID>? questItems = __instance.list_0;
            HashSet<MongoID>? questItemSet = null;
            if (onlyKnown && questItems != null && questItems.Count > 16)
            {
                questItemSet = new HashSet<MongoID>(questItems);
            }

            Dictionary<HandbookNode, int>? childCountMemo = setChildCount && dictionary.Count > 0
                ? new Dictionary<HandbookNode, int>(dictionary.Count)
                : null;
            bool anyNewItem = false;

            foreach (HandbookNode value in dictionary.Values)
            {
                Item? item = value.Data.Item;
                if (onlyKnown && value.Data.Type == ENodeType.Item)
                {
                    if (item != null && item.QuestItem)
                    {
                        bool hasQuestItem = questItemSet != null
                            ? questItemSet.Contains(item.TemplateId)
                            : questItems != null && questItems.Contains(item.TemplateId);
                        if (!hasQuestItem)
                            continue;
                    }

                    bool isNew;
                    if (item != null && item.ExaminedByDefault)
                    {
                        isNew = false;
                    }
                    else
                    {
                        isNew = knownDict == null
                            || !knownDict.TryGetValue(value.Data.Id, out bool viewed)
                            || !viewed;
                    }

                    value.New = isNew;
                    if (isNew)
                    {
                        anyNewItem = true;
                        __instance.NewNodesCount++;
                    }
                }

                if (setChildCount)
                {
                    value.Count = ComputeHandbookChildCount(value, childCountMemo!);
                }
            }

            // Wire Parent references once across surviving dictionary entries (matching vanilla, where nodes
            // removed in Pass 2 never invoke CacheParentsAndDepth() and thus leave their orphans with Parent == null).
            foreach (HandbookNode node in dictionary.Values)
            {
                if (node.ChildrenDict.Count == 0)
                    continue;

                foreach (HandbookNode child in node.ChildrenDict.Values)
                {
                    child.Parent = node;
                }
            }

            Dictionary<HandbookNode, byte>? newDescendantMemo = anyNewItem
                ? new Dictionary<HandbookNode, byte>(dictionary.Count)
                : null;

            foreach (HandbookNode node in dictionary.Values)
            {
                if (node.Data.Type == ENodeType.Category)
                {
                    node.New = anyNewItem && HasAnyNewHandbookDescendant(node, newDescendantMemo!);
                }
            }

            // Populate Category and Depth top-down from roots once per node instead of depth times.
            var visited = new HashSet<HandbookNode>();
            foreach (HandbookNode node in dictionary.Values)
            {
                if (node.Parent == null)
                {
                    PopulateHandbookCategoryAndDepth(node, Array.Empty<string>(), 0, visited);
                }
            }

            // Cycle safety: if malformed data created a parent cycle with no root, fall back cleanly.
            if (visited.Count < dictionary.Count)
            {
                foreach (HandbookNode node in dictionary.Values)
                {
                    if (!visited.Contains(node))
                    {
                        node.Category = Array.Empty<string>();
                        node.Depth = 0;
                    }
                }
            }

            __result = dictionary;
            Interlocked.Increment(ref HandbookTreesBuiltFast);
            return false;
        }
        catch (Exception ex)
        {
            __instance._newNodesCount = savedNewNodesCount;
            RuntimeGate.Fail(Settings.FastHandbookLookup, ex, "Handbook.CreateNodeTree");
            return true;
        }
    }

    private static int ComputeHandbookChildCount(HandbookNode node, Dictionary<HandbookNode, int> memo)
    {
        if (node.ChildrenDict.Count == 0)
            return 0;

        if (memo.TryGetValue(node, out int cached))
            return cached >= 0 ? cached : 0;

        memo[node] = -1; // Cycle guard
        int total = 0;
        foreach (HandbookNode child in node.ChildrenDict.Values)
        {
            if (child.ChildrenDict.Count > 0)
                total += ComputeHandbookChildCount(child, memo);
            else if (child.Data.Type == ENodeType.Item)
                total++;
        }

        memo[node] = total;
        return total;
    }

    private static bool HasAnyNewHandbookDescendant(HandbookNode node, Dictionary<HandbookNode, byte> memo)
    {
        if (node.ChildrenDict.Count == 0)
            return false;

        if (memo.TryGetValue(node, out byte state))
            return state == 2;

        memo[node] = 0; // Visiting (cycle guard)
        bool found = false;
        foreach (HandbookNode child in node.ChildrenDict.Values)
        {
            if (child.New || HasAnyNewHandbookDescendant(child, memo))
            {
                found = true;
                break;
            }
        }

        memo[node] = found ? (byte)2 : (byte)1;
        return found;
    }

    private static void PopulateHandbookCategoryAndDepth(
        HandbookNode node,
        string[] category,
        int depth,
        HashSet<HandbookNode> visited)
    {
        if (!visited.Add(node))
            return;

        node.Category = category;
        node.Depth = category.Length;

        if (node.ChildrenDict.Count == 0 || depth >= HandbookTreeHelper.MaxTreeDepth)
            return;

        string? nodeName = node.Data.Name;
        foreach (HandbookNode child in node.ChildrenDict.Values)
        {
            string[] childCategory = HandbookTreeHelper.BuildChildCategory(category, nodeName);
            PopulateHandbookCategoryAndDepth(child, childCategory, depth + 1, visited);
        }
    }

    // -------------------------------------------------------------------------
    // 5. FastFilterPanel
    // -------------------------------------------------------------------------

    private static void EnableFilterPanelFastPath(Harmony harmony)
    {
        try
        {
            var mFilterByType = AccessTools.Method(typeof(FilterPanel), nameof(FilterPanel.FilterItemByType), new[] { typeof(Item), typeof(Type[]) });
            if (mFilterByType != null)
                harmony.Patch(mFilterByType, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(FilterItemByTypePrefix))));

            var fRules = AccessTools.Field(typeof(FilterPanel), "_filterRules");
            _filterRules = fRules?.GetValue(null) as FilterPanel.FilterRule[];
            if (_filterRules != null
                && AccessTools.Field(typeof(FilterPanel), "_items") != null
                && AccessTools.Field(typeof(FilterPanel), "_filterTabTypes") != null)
            {
                _filterPanelItems = AccessTools.FieldRefAccess<FilterPanel, HashSet<Item>>("_items");
                _filterPanelTabs = AccessTools.FieldRefAccess<FilterPanel, Dictionary<FilterPanel.EFilterItemType, FilterTab>>("_filterTabTypes");

                var mReg = AccessTools.DeclaredMethod(typeof(FilterPanel), nameof(FilterPanel.RegisterItem), new[] { typeof(Item) });
                var mUnreg = AccessTools.DeclaredMethod(typeof(FilterPanel), nameof(FilterPanel.UnregisterItem), new[] { typeof(Item) });
                var mAlpha = AccessTools.DeclaredMethod(typeof(FilterPanel), nameof(FilterPanel.SetFilterTabAlpha), new[] { typeof(Item) });
                if (mReg != null)
                    harmony.Patch(mReg, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(FilterPanelRegisterItemPrefix))));
                if (mUnreg != null)
                    harmony.Patch(mUnreg, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(FilterPanelUnregisterItemPrefix))));
                if (mAlpha != null)
                    harmony.Patch(mAlpha, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(FilterPanelSetAlphaPrefix))));
            }

            if (AccessTools.Field(typeof(HandbookFilterPanel), "handbook") != null
                && AccessTools.Field(typeof(HandbookFilterPanel), "_registeredCategoryNodes") != null
                && AccessTools.Field(typeof(HandbookFilterPanel), "_registeredCategories") != null
                && AccessTools.Field(typeof(HandbookFilterPanel), "_barterCategoryIndex") != null)
            {
                _hbPanelHandbook = AccessTools.FieldRefAccess<HandbookFilterPanel, Handbook>("handbook");
                _hbPanelNodes = AccessTools.FieldRefAccess<HandbookFilterPanel, List<HandbookNode>>("_registeredCategoryNodes");
                _hbPanelCategories = AccessTools.FieldRefAccess<HandbookFilterPanel, Dictionary<string, HashSet<Item>>>("_registeredCategories");
                _hbPanelBarterIndex = AccessTools.FieldRefAccess<HandbookFilterPanel, int>("_barterCategoryIndex");

                var mHbAlpha = AccessTools.DeclaredMethod(typeof(HandbookFilterPanel), nameof(HandbookFilterPanel.SetFilterTabAlpha), new[] { typeof(Item) });
                var mHbBarter = AccessTools.DeclaredMethod(typeof(HandbookFilterPanel), nameof(HandbookFilterPanel.SetBarterAlpha), Type.EmptyTypes);
                if (mHbAlpha != null)
                    harmony.Patch(mHbAlpha, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(HandbookFilterPanelSetAlphaPrefix))));
                if (mHbBarter != null)
                    harmony.Patch(mHbBarter, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(HandbookFilterPanelSetBarterAlphaPrefix))));
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] FastFilterPanel skipped: {ex.Message}");
        }
    }

    private static bool IsAssignableCached(Type baseType, Type derivedType)
    {
        if (ReferenceEquals(baseType, derivedType)) return true;

        var gen = _cacheGen;
        var cache = _tlsAssignableCache;
        if (cache == null || _tlsAssignableGen != gen)
        {
            cache = new Dictionary<TypePair, bool>(128);
            _tlsAssignableCache = cache;
            _tlsAssignableGen = gen;
        }

        var key = new TypePair(baseType, derivedType);
        if (cache.TryGetValue(key, out var result)) return result;

        result = baseType.IsAssignableFrom(derivedType);
        if (cache.Count < MaxTypePairCacheEntries)
        {
            cache[key] = result;
        }

        return result;
    }

    private static bool FilterItemByTypePrefix(Item item, Type[] types, ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel || item == null || types == null) return true;
        try
        {
            var itemType = item.GetType();
            for (var i = 0; i < types.Length; i++)
            {
                var targetType = types[i];
                if (targetType == null) return true;
                if (IsAssignableCached(targetType, itemType))
                {
                    __result = true;
                    Interlocked.Increment(ref FilterPanelFastOps);
                    return false;
                }
            }

            __result = false;
            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "FilterPanel.FilterItemByType");
            return true;
        }
    }

    private static bool NeedsInteractableUpdate(FilterTab tab, bool want)
    {
        if (tab.Interactable != want) return true;
        var expectedImgAlpha = want ? 1f : 0.15f;
        if (tab._filterIcon != null && Math.Abs(tab._filterIcon.color.a - expectedImgAlpha) > 0.01f) return true;
        if (tab._targetImage != null && Math.Abs(tab._targetImage.color.a - expectedImgAlpha) > 0.01f) return true;
        if (tab._canvasGroup != null)
        {
            var expectedCgAlpha = want ? 1f : 0.3f;
            if (Math.Abs(tab._canvasGroup.alpha - expectedCgAlpha) > 0.01f
                || tab._canvasGroup.interactable != want
                || tab._canvasGroup.blocksRaycasts != want)
            {
                return true;
            }
        }

        var box = _filterTabFeedback.GetOrCreateValue(tab);
        var fb = box.Feedback;
        if (!box.Resolved || (fb == null && !ReferenceEquals(fb, null)))
        {
            fb = tab.GetComponent<ButtonFeedback>();
            box.Feedback = fb;
            box.Resolved = true;
        }
        if (fb != null && fb.enabled != want) return true;

        return false;
    }

    private static bool FilterPanelRegisterItemPrefix(FilterPanel __instance, Item item)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel || __instance.GetType() != typeof(FilterPanel)) return true;
        var rules = _filterRules;
        var itemsRef = _filterPanelItems;
        var tabsRef = _filterPanelTabs;
        if (rules == null || itemsRef == null || tabsRef == null) return true;

        var items = itemsRef(__instance);
        var tabTypes = tabsRef(__instance);
        if (tabTypes.Count < rules.Length) return true;

        var added = false;
        try
        {
            added = items.Add(item);
            if (!added)
            {
                Interlocked.Increment(ref FilterPanelFastOps);
                return false;
            }

            for (var i = 0; i < rules.Length; i++)
            {
                var rule = rules[i];
                if (!tabTypes.TryGetValue(rule.Type, out var tab))
                {
                    items.Remove(item);
                    return true;
                }
                if (rule.Type == FilterPanel.EFilterItemType.All)
                {
                    if (NeedsInteractableUpdate(tab, true)) tab.SetInteractable(true);
                }
                else if (NeedsInteractableUpdate(tab, true) && rule.Check(item))
                {
                    // `item` was just added to `items`, so items.Any(rule.Check) is guaranteed true.
                    tab.SetInteractable(true);
                }
            }

            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            if (added) items.Remove(item);
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "FilterPanel.RegisterItem");
            return true;
        }
    }

    private static bool FilterPanelUnregisterItemPrefix(FilterPanel __instance, Item item)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel || __instance.GetType() != typeof(FilterPanel)) return true;
        var rules = _filterRules;
        var itemsRef = _filterPanelItems;
        var tabsRef = _filterPanelTabs;
        if (rules == null || itemsRef == null || tabsRef == null) return true;

        var items = itemsRef(__instance);
        var removed = false;
        try
        {
            removed = items.Remove(item);
            if (!removed)
            {
                Interlocked.Increment(ref FilterPanelFastOps);
                return false;
            }

            UpdateFilterPanelTabs(item, rules, items, tabsRef(__instance));
            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            if (removed) items.Add(item);
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "FilterPanel.UnregisterItem");
            return true;
        }
    }

    private static bool FilterPanelSetAlphaPrefix(FilterPanel __instance, Item item)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel || __instance.GetType() != typeof(FilterPanel)) return true;
        var rules = _filterRules;
        var itemsRef = _filterPanelItems;
        var tabsRef = _filterPanelTabs;
        if (rules == null || itemsRef == null || tabsRef == null) return true;

        try
        {
            UpdateFilterPanelTabs(item, rules, itemsRef(__instance), tabsRef(__instance));
            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "FilterPanel.SetFilterTabAlpha");
            return true;
        }
    }

    private static void UpdateFilterPanelTabs(
        Item item,
        FilterPanel.FilterRule[] rules,
        HashSet<Item> items,
        Dictionary<FilterPanel.EFilterItemType, FilterTab> tabTypes)
    {
        for (var i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            if (!tabTypes.TryGetValue(rule.Type, out var tab)) continue;
            if (rule.Type == FilterPanel.EFilterItemType.All)
            {
                if (NeedsInteractableUpdate(tab, true)) tab.SetInteractable(true);
            }
            else if (rule.Check(item))
            {
                var any = false;
                foreach (var existing in items)
                {
                    if (rule.Check(existing))
                    {
                        any = true;
                        break;
                    }
                }

                if (NeedsInteractableUpdate(tab, any)) tab.SetInteractable(any);
            }
        }
    }

    private static bool HandbookFilterPanelSetAlphaPrefix(HandbookFilterPanel __instance, Item item)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel || item == null) return true;
        var hbRef = _hbPanelHandbook;
        var nodesRef = _hbPanelNodes;
        var catsRef = _hbPanelCategories;
        if (hbRef == null || nodesRef == null || catsRef == null) return true;

        try
        {
            var hb = hbRef(__instance);
            var nodes = nodesRef(__instance);
            var tabs = __instance._filterTabs;
            if (hb == null || nodes == null || tabs == null) return true;

            var handbookNode = hb[item.TemplateId];
            if (handbookNode == null)
            {
                Interlocked.Increment(ref FilterPanelFastOps);
                return false;
            }

            var table = _hbPanelCache;
            var cache = table.GetOrCreateValue(__instance);
            if (!ReferenceEquals(cache.LastNodes, nodes) || cache.LastCount != nodes.Count)
            {
                cache.CategoryToIndex.Clear();
                for (var i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    var nid = n?.Data?.Id;
                    if (nid != null && !cache.CategoryToIndex.ContainsKey(nid))
                    {
                        cache.CategoryToIndex[nid] = i;
                    }
                }

                cache.LastNodes = nodes;
                cache.LastCount = nodes.Count;
            }

            var cats = catsRef(__instance);
            for (var parent = handbookNode.Parent; parent != null; parent = parent.Parent)
            {
                var pid = parent.Data?.Id;
                if (pid == null) continue;
                if (!cache.CategoryToIndex.TryGetValue(pid, out var idx)) continue;
                if ((uint)idx >= (uint)tabs.Length) continue;
                if (!cats.TryGetValue(pid, out var bucket)) continue;

                var want = bucket.Count > 0;
                var tab = tabs[idx];
                if (tab != null && NeedsInteractableUpdate(tab, want))
                {
                    tab.SetInteractable(want);
                }
            }

            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "HandbookFilterPanel.SetFilterTabAlpha");
            return true;
        }
    }

    private static bool HandbookFilterPanelSetBarterAlphaPrefix(HandbookFilterPanel __instance)
    {
        if (!_initialized || !RuntimeGate.GateFastFilterPanel) return true;
        var nodesRef = _hbPanelNodes;
        var catsRef = _hbPanelCategories;
        var barterIdxRef = _hbPanelBarterIndex;
        if (nodesRef == null || catsRef == null || barterIdxRef == null) return true;

        try
        {
            var idx = barterIdxRef(__instance);
            if (idx < 0) return false;

            var nodes = nodesRef(__instance);
            var tabs = __instance._filterTabs;
            if (nodes == null || tabs == null || (uint)idx >= (uint)nodes.Count || (uint)idx >= (uint)tabs.Length)
                return true;

            var catId = nodes[idx]?.Data?.Id;
            if (catId == null) return true;
            if (!catsRef(__instance).TryGetValue(catId, out var bucket)) return true;

            var want = bucket.Count > 0;
            var tab = tabs[idx];
            if (tab != null && NeedsInteractableUpdate(tab, want))
            {
                tab.SetInteractable(want);
            }

            Interlocked.Increment(ref FilterPanelFastOps);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastFilterPanel, ex, "HandbookFilterPanel.SetBarterAlpha");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 6. TrimTradingItemViewRebuilds
    // -------------------------------------------------------------------------

    private static void EnableTradingUiTrimFastPath(Harmony harmony)
    {
        try
        {
            var fRot = AccessTools.Field(typeof(ItemView), "_itemRotation");
            var fModSlot = AccessTools.Field(typeof(TradingItemView), "ModSlotView");
            var fBeingSold = AccessTools.Field(typeof(TradingItemView), "_isBeingSold");
            var fNoScheme = AccessTools.Field(typeof(TradingItemView), "_hasNoScheme");
            var fOutOfStock = AccessTools.Field(typeof(TradingItemView), "_outOfStock");
            var fPriceLow = AccessTools.Field(typeof(TradingItemView), "_priceTooLow");
            var mBaseUpdateInfo = AccessTools.DeclaredMethod(typeof(GridItemView), nameof(GridItemView.UpdateInfo), Type.EmptyTypes);

            if (fRot != null && fModSlot != null && fBeingSold != null && fNoScheme != null
                && fOutOfStock != null && fPriceLow != null && mBaseUpdateInfo != null)
            {
                _itemViewRotation = AccessTools.FieldRefAccess<ItemView, ItemRotation>("_itemRotation");
                _tradingModSlotView = AccessTools.FieldRefAccess<TradingItemView, bool>("ModSlotView");
                _tradingIsBeingSold = AccessTools.FieldRefAccess<TradingItemView, BindableState<bool>>("_isBeingSold");
                _tradingHasNoScheme = AccessTools.FieldRefAccess<TradingItemView, BindableState<bool>>("_hasNoScheme");
                _tradingOutOfStock = AccessTools.FieldRefAccess<TradingItemView, BindableState<bool>>("_outOfStock");
                _tradingPriceTooLow = AccessTools.FieldRefAccess<TradingItemView, BindableState<bool>>("_priceTooLow");

                // Non-virtual call to GridItemView.UpdateInfo so TradingItemView.UpdateInfo prefix
                // runs base.UpdateInfo() (including any patches on GridItemView.UpdateInfo) without
                // recursing into TradingItemView.UpdateInfo.
                var dm = new DynamicMethod(
                    "EngineFixes_CallGridItemViewUpdateInfo",
                    typeof(void),
                    new[] { typeof(GridItemView) },
                    typeof(MenuUiOpt).Module,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mBaseUpdateInfo);
                il.Emit(OpCodes.Ret);
                _callGridItemViewUpdateInfo = (GridItemViewUpdateInfoFn)dm.CreateDelegate(typeof(GridItemViewUpdateInfoFn));

                var mSetPrice = AccessTools.DeclaredMethod(typeof(TradingItemView), nameof(TradingItemView.SetPrice), new[] { typeof(Trader.ItemPrice?) });
                var mUpdateInfo = AccessTools.DeclaredMethod(typeof(TradingItemView), nameof(TradingItemView.UpdateInfo), Type.EmptyTypes);
                var mSetCount = AccessTools.DeclaredMethod(typeof(TradingItemView), nameof(TradingItemView.SetCountValue), Type.EmptyTypes);
                var mSetContainer = AccessTools.DeclaredMethod(typeof(TradingItemView), nameof(TradingItemView.SetContainerCanvasGroup), new[] { typeof(CompoundItem) });

                if (mSetPrice != null)
                    harmony.Patch(mSetPrice, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(TradingSetPricePrefix))));
                if (mUpdateInfo != null)
                    harmony.Patch(mUpdateInfo, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(TradingUpdateInfoPrefix))));
                if (mSetCount != null)
                    harmony.Patch(mSetCount, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(TradingSetCountValuePrefix))));
                if (mSetContainer != null)
                    harmony.Patch(mSetContainer, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(TradingSetContainerCanvasGroupPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] TradingItemView members missing, skipping TradingItemView trims");
            }

            var mWishlistActive = AccessTools.DeclaredMethod(typeof(WishlistGridView), nameof(WishlistGridView.SetElementsActive), new[] { typeof(bool) });
            if (mWishlistActive != null)
                harmony.Patch(mWishlistActive, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(WishlistSetElementsActivePrefix))));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] TrimTradingItemViewRebuilds skipped: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetActiveIfChanged(GameObject go, bool active)
    {
        if (go.activeSelf != active)
        {
            go.SetActive(active);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCanvasUnlockIfChanged(CanvasGroup cg, bool unlocked)
    {
        var targetAlpha = unlocked ? 1f : 0.3f;
        if (cg.alpha != targetAlpha) cg.alpha = targetAlpha;
        if (cg.interactable != unlocked) cg.interactable = unlocked;
    }

    private static bool ComputeIsTransparent(TradingItemView view)
    {
        var t = view.GetType();
        if (t != typeof(TradingItemView) && t != typeof(TradingPlayerItemView))
        {
            return view.IsTransparent;
        }

        if (_tradingIsBeingSold!(view).Value
            || _tradingHasNoScheme!(view).Value
            || _tradingPriceTooLow!(view).Value
            || _tradingOutOfStock!(view).Value)
        {
            return true;
        }

        if (view.Item is ArmorPlate) return false;
        if (view.IsDisabledDrag.Value) return true;
        var err = view.RemoveError.Value;
        return err != null && err is not Slot.TakeNotExaminedError;
    }

    private static bool TradingSetPricePrefix(TradingItemView __instance, Trader.ItemPrice? price)
    {
        if (!_initialized || !RuntimeGate.GateTrimTradingItemViewRebuilds) return true;
        if (_tradingHasNoScheme == null || _tradingPriceTooLow == null || _itemViewRotation == null) return true;

        try
        {
            var hasValue = price.HasValue;
            var amount = price?.Amount ?? 0;
            _tradingHasNoScheme(__instance).Value = !hasValue;
            _tradingPriceTooLow(__instance).Value = hasValue && amount < 1;

            var hide = !hasValue || amount < 1;
            var showPrice = !hide;
            var showCurrency = false;
            var showSchemeIcon = false;

            var cg = __instance.CanvasGroup;
            if (cg != null)
            {
                SetCanvasUnlockIfChanged(cg, !ComputeIsTransparent(__instance));
            }

            if (!hide)
            {
                var item = __instance.Item;
                var priceText = item.CalculateRotatedSize(_itemViewRotation(__instance)).X == 1
                    ? amount.ToStringReduceThousands()
                    : amount.ToString();
                if (__instance._price.text != priceText)
                {
                    __instance._price.text = priceText;
                }

                var currencyId = price!.Value.CurrencyId;
                if (CurrencyUtil.TryGetCurrencyType(currencyId, out var currencyType))
                {
                    showCurrency = true;
                    var currencyChar = CurrencyUtil.GetCurrencyChar(currencyType);
                    if (__instance._currency.text != currencyChar)
                    {
                        __instance._currency.text = currencyChar;
                    }
                }
                else
                {
                    showSchemeIcon = true;
                    var sprite = EFTHardSettings.Instance.StaticIcons.GetSmallCurrencySign(currencyId);
                    var icon = __instance._schemeIcon;
                    if (!ReferenceEquals(icon.sprite, sprite))
                    {
                        icon.sprite = sprite;
                        icon.SetNativeSize();
                    }
                    else if (sprite != null)
                    {
                        var ppu = icon.pixelsPerUnit;
                        if (ppu > 0f)
                        {
                            var nativeW = sprite.rect.width / ppu;
                            var nativeH = sprite.rect.height / ppu;
                            var rt = icon.rectTransform;
                            var sd = rt.sizeDelta;
                            if (rt.anchorMax != rt.anchorMin
                                || Math.Abs(sd.x - nativeW) > 0.01f
                                || Math.Abs(sd.y - nativeH) > 0.01f)
                            {
                                icon.SetNativeSize();
                            }
                        }
                        else
                        {
                            icon.SetNativeSize();
                        }
                    }
                }
            }

            SetActiveIfChanged(__instance._currency.gameObject, showCurrency);
            SetActiveIfChanged(__instance._schemeIcon.gameObject, showSchemeIcon);
            SetActiveIfChanged(__instance._price.gameObject, showPrice);

            Interlocked.Increment(ref TradingUiTrims);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimTradingItemViewRebuilds, ex, "TradingItemView.SetPrice");
            return true;
        }
    }

    private static bool TradingUpdateInfoPrefix(TradingItemView __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimTradingItemViewRebuilds) return true;
        var baseUpdate = _callGridItemViewUpdateInfo;
        var modSlotRef = _tradingModSlotView;
        var outOfStockRef = _tradingOutOfStock;
        if (baseUpdate == null || modSlotRef == null || outOfStockRef == null) return true;

        try
        {
            baseUpdate(__instance);
            __instance.UpdateScheme();

            var item = __instance.Item;
            if (item == null) return false;

            if (item is CompoundItem compound)
            {
                __instance.SetContainerCanvasGroup(compound);
            }

            if (item is not Weapon && !modSlotRef(__instance))
            {
                SetActiveIfChanged(__instance.Caption.gameObject, false);
            }

            var showValue = !__instance.IsBeingExamined.Value || item.StackObjectsCount > 1;
            if (!showValue)
            {
                var resource = item.GetItemComponent<ResourceComponent>();
                if (resource != null && resource.MaxResource > 0f)
                {
                    showValue = true;
                }
            }

            SetActiveIfChanged(__instance.ItemValue.gameObject, showValue);
            // Match vanilla unconditionally: GridItemView.UpdateInfo -> SetCountValue sets
            // _outOfStock = true, then UpdateScheme -> SetPrice overwrites CanvasGroup.alpha = 0.3f,
            // so the true -> false -> true transition here re-fires Transparency back to 0.5f.
            outOfStockRef(__instance).Value = false;
            __instance.SetCountValue();

            Interlocked.Increment(ref TradingUiTrims);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimTradingItemViewRebuilds, ex, "TradingItemView.UpdateInfo");
            return true;
        }
    }

    private static bool TradingSetCountValuePrefix(TradingItemView __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimTradingItemViewRebuilds || _tradingOutOfStock == null) return true;
        try
        {
            var item = __instance.Item;
            var outOfStock = false;
            if (item.UnlimitedCount)
            {
                __instance.SetItemValue(GridItemView.EItemValueFormat.OneValue, display: true, GridItemView.GetStackColor(item), "A LOT".Localized());
            }
            else if (item.IsEmptyStack)
            {
                outOfStock = true;
                __instance.SetItemValue(GridItemView.EItemValueFormat.OneValue, display: true, "#00000000", string.Empty);
                var cellSize = item.CalculateCellSize();
                var width = __instance.ItemRotation == ItemRotation.Horizontal ? cellSize.X : cellSize.Y;
                var oosText = width > 1 ? "OUT OF STOCK".Localized() : "0";
                if (__instance._outOfStockText.text != oosText)
                {
                    __instance._outOfStockText.text = oosText;
                }
            }
            else if (item.StackObjectsCount != 1)
            {
                __instance.SetItemValue(GridItemView.EItemValueFormat.OneValue, display: true, GridItemView.GetStackColor(item), item.StackObjectsCount);
            }

            _tradingOutOfStock(__instance).Value = outOfStock;
            SetActiveIfChanged(__instance._outOfStockPanel, outOfStock);

            Interlocked.Increment(ref TradingUiTrims);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimTradingItemViewRebuilds, ex, "TradingItemView.SetCountValue");
            return true;
        }
    }

    private static bool TradingSetContainerCanvasGroupPrefix(TradingItemView __instance, CompoundItem item)
    {
        if (!_initialized || !RuntimeGate.GateTrimTradingItemViewRebuilds || item == null) return true;
        try
        {
            var grids = item.Grids;
            if (grids == null) return true;

            var hasAnyItem = false;
            for (var i = 0; i < grids.Length; i++)
            {
                var grid = grids[i];
                var col = grid?.ItemCollection;
                if (col == null || col.Count == 0) continue;

                var list = col.ItemsList;
                for (var j = 0; j < list.Count; j++)
                {
                    if (list[j] != null)
                    {
                        hasAnyItem = true;
                        break;
                    }
                }

                if (hasAnyItem) break;
            }

            if (hasAnyItem && __instance.CanvasGroup != null)
            {
                SetCanvasUnlockIfChanged(__instance.CanvasGroup, false);
            }

            Interlocked.Increment(ref TradingUiTrims);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimTradingItemViewRebuilds, ex, "TradingItemView.SetContainerCanvasGroup");
            return true;
        }
    }

    private static bool WishlistSetElementsActivePrefix(WishlistGridView __instance, bool active)
    {
        if (!_initialized || !RuntimeGate.GateTrimTradingItemViewRebuilds) return true;
        try
        {
            if (__instance._glow != null) SetActiveIfChanged(__instance._glow, active);
            if (__instance._border != null) SetActiveIfChanged(__instance._border, active);
            if (__instance._icon != null) SetActiveIfChanged(__instance._icon.gameObject, active);
            Interlocked.Increment(ref TradingUiTrims);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimTradingItemViewRebuilds, ex, "WishlistGridView.SetElementsActive");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 7. FastCompoundExtraSize (Wave 7B): CompoundItem.CalculateExtraSize
    // -------------------------------------------------------------------------

    private static void EnableCompoundExtraSizeFastPath(Harmony harmony)
    {
        try
        {
            var target = AccessTools.DeclaredMethod(
                typeof(CompoundItem),
                nameof(CompoundItem.CalculateExtraSize),
                new[] { typeof(FoldableComponent), typeof(bool), typeof(Slot), typeof(Item) });
            var prefix = AccessTools.Method(typeof(MenuUiOpt), nameof(CompoundCalculateExtraSizePrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[MenuUiOpt] CompoundItem.CalculateExtraSize not found, skipping FastCompoundExtraSize");
                return;
            }

            // Pre-seed known vanilla ContainerCollection subclasses so first lookups are instant.
            _containerKindCache[typeof(CompoundItem)] = ContainerDispatchKind.CompoundItem;
            _containerKindCache[typeof(Weapon)] = ContainerDispatchKind.Weapon;
            _containerKindCache[typeof(Launcher)] = ContainerDispatchKind.Launcher;
            _containerKindCache[typeof(Magazine)] = ContainerDispatchKind.Magazine;
            _containerKindCache[typeof(CylinderMagazine)] = ContainerDispatchKind.CylinderMagazine;
            _containerKindCache[typeof(AmmoBox)] = ContainerDispatchKind.AmmoBox;
            _containerKindCache[typeof(SortingTable)] = ContainerDispatchKind.SortingTable;

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] FastCompoundExtraSize skipped: {ex.Message}");
        }
    }

    private static ContainerDispatchKind ResolveContainerKind(Type type)
    {
        var prop = type.GetProperty(
            nameof(ContainerCollection.Containers),
            BindingFlags.Public | BindingFlags.Instance);
        var declaring = prop?.GetGetMethod(false)?.DeclaringType;
        if (declaring == typeof(CompoundItem)) return ContainerDispatchKind.CompoundItem;
        if (declaring == typeof(Weapon)) return ContainerDispatchKind.Weapon;
        if (declaring == typeof(Launcher)) return ContainerDispatchKind.Launcher;
        if (declaring == typeof(Magazine)) return ContainerDispatchKind.Magazine;
        if (declaring == typeof(CylinderMagazine)) return ContainerDispatchKind.CylinderMagazine;
        if (declaring == typeof(AmmoBox)) return ContainerDispatchKind.AmmoBox;
        if (declaring == typeof(SortingTable)) return ContainerDispatchKind.SortingTable;
        return ContainerDispatchKind.Fallback;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ContainerDispatchKind GetContainerKind(ContainerCollection col)
    {
        var type = col.GetType();
        if (_containerKindCache.TryGetValue(type, out var kind)) return kind;
        kind = ResolveContainerKind(type);
        _containerKindCache[type] = kind;
        return kind;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FoldableComponent? GetFoldableComponentFast(Item item)
    {
        var comps = item.Components;
        if (comps != null)
        {
            for (var i = 0; i < comps.Count; i++)
            {
                if (comps[i] is FoldableComponent fc) return fc;
            }
        }

        var readonlyComps = item.Template?.GetReadonlyComponents();
        if (readonlyComps != null)
        {
            for (var i = 0; i < readonlyComps.Count; i++)
            {
                if (readonlyComps[i] is FoldableComponent fc) return fc;
            }
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlotMergesWithChildren(Slot slot, ContainerCollection owner)
    {
        var mode = slot.MergeContainerWithChildren;
        if (mode == EParentMergeType.Merge) return true;
        if (mode == EParentMergeType.InheritFromItem)
        {
            var parent = slot.ParentItem;
            return ReferenceEquals(parent, owner) || (parent != null && parent.MergesWithChildren);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushSlot(
        List<Item> stack,
        Slot? slot,
        ContainerCollection owner,
        Slot? foldedSlot,
        Slot? overrideSlot,
        Item? overrideSlotContent)
    {
        if (slot == null || !SlotMergesWithChildren(slot, owner) || ReferenceEquals(slot, foldedSlot))
            return;

        if (ReferenceEquals(slot, overrideSlot))
        {
            if (overrideSlotContent != null) stack.Add(overrideSlotContent);
            return;
        }

        var contained = slot.ContainedItem;
        if (contained != null) stack.Add(contained);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushSlotArray(
        List<Item> stack,
        Slot[]? slots,
        ContainerCollection owner,
        Slot? foldedSlot,
        Slot? overrideSlot,
        Item? overrideSlotContent)
    {
        if (slots == null) return;
        for (var i = 0; i < slots.Length; i++)
        {
            PushSlot(stack, slots[i], owner, foldedSlot, overrideSlot, overrideSlotContent);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushGridArray(List<Item> stack, EFT.InventoryLogic.Grid[]? grids, ContainerCollection owner)
    {
        if (grids == null) return;
        for (var i = 0; i < grids.Length; i++)
        {
            var grid = grids[i];
            if (grid == null) continue;
            // Grid.MergeContainerWithChildren is always EParentMergeType.InheritFromItem.
            var parent = grid.ParentItem;
            if (!ReferenceEquals(parent, owner) && (parent == null || !parent.MergesWithChildren))
                continue;

            var col = grid.ItemCollection;
            if (col == null || col.Count == 0) continue;

            // Dictionary<Item, LocationInGrid>.KeyCollection.GetEnumerator() is a struct (zero-alloc)
            // and matches Grid.Items => ItemCollection.Keys identically.
            foreach (var child in col.Keys)
            {
                if (child != null) stack.Add(child);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushStackSlot(List<Item> stack, StackSlot? stackSlot, ContainerCollection owner)
    {
        if (stackSlot == null) return;
        // StackSlot.MergeContainerWithChildren is always EParentMergeType.InheritFromItem.
        var parent = stackSlot.ParentItem;
        if (!ReferenceEquals(parent, owner) && (parent == null || !parent.MergesWithChildren))
            return;

        var items = stackSlot._items;
        if (items == null) return;
        for (var i = 0; i < items.Count; i++)
        {
            var child = items[i];
            if (child != null) stack.Add(child);
        }
    }

    private static bool CompoundCalculateExtraSizePrefix(
        CompoundItem __instance,
        FoldableComponent? overrideFoldable,
        bool overrideValue,
        Slot? overrideSlot,
        Item? overrideSlotContent,
        ref ExtraSize __result)
    {
        if (!_initialized || !RuntimeGate.GateFastCompoundExtraSize || __instance == null) return true;

        var stack = _extraSizeStack;
        if (stack == null)
        {
            stack = new List<Item>(32);
            _extraSizeStack = stack;
        }

        var baseCount = stack.Count;
        try
        {
            ExtraSize extraSize = default;
            stack.Add(__instance);

            while (stack.Count > baseCount)
            {
                var last = stack.Count - 1;
                var item = stack[last];
                stack.RemoveAt(last);

                var foldable = GetFoldableComponentFast(item);
                bool isFolded;
                if (!ReferenceEquals(foldable, overrideFoldable))
                {
                    isFolded = foldable != null && foldable.Folded;
                }
                else
                {
                    if (foldable == null && overrideValue)
                    {
                        // Preserve exact vanilla exception semantics for invalid (null, true) override.
                        return true;
                    }
                    isFolded = overrideValue;
                }

                Slot? foldedSlot = isFolded ? foldable!.FoldedSlot : null;
                var isRoot = ReferenceEquals(item, __instance);
                ExtraSize op = isRoot ? default : item.Template.ExtraSize;
                if (isFolded)
                {
                    if (isRoot)
                    {
                        op.ForcedRight -= foldable!.SizeReduceRight;
                    }
                    else
                    {
                        op.Right -= foldable!.SizeReduceRight;
                    }
                }

                // Exact inline ExtraSize.Merge(extraSize, op).
                if (op.Left > extraSize.Left) extraSize.Left = op.Left;
                if (op.Right > extraSize.Right) extraSize.Right = op.Right;
                if (op.Up > extraSize.Up) extraSize.Up = op.Up;
                if (op.Down > extraSize.Down) extraSize.Down = op.Down;
                extraSize.ForcedLeft += op.ForcedLeft;
                extraSize.ForcedRight += op.ForcedRight;
                extraSize.ForcedUp += op.ForcedUp;
                extraSize.ForcedDown += op.ForcedDown;

                if (item is not ContainerCollection containerCollection || !containerCollection.MergesWithChildren)
                    continue;

                switch (GetContainerKind(containerCollection))
                {
                    case ContainerDispatchKind.CompoundItem:
                    {
                        var comp = (CompoundItem)containerCollection;
                        PushSlotArray(stack, comp.Slots, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        PushGridArray(stack, comp.Grids, containerCollection);
                        break;
                    }
                    case ContainerDispatchKind.Weapon:
                    {
                        var weapon = (Weapon)containerCollection;
                        PushSlotArray(stack, weapon.Slots, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        PushGridArray(stack, weapon.Grids, containerCollection);
                        PushSlotArray(stack, weapon.Chambers, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        break;
                    }
                    case ContainerDispatchKind.Launcher:
                    {
                        var launcher = (Launcher)containerCollection;
                        PushSlotArray(stack, launcher.Slots, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        PushGridArray(stack, launcher.Grids, containerCollection);
                        PushSlotArray(stack, launcher.Chambers, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        break;
                    }
                    case ContainerDispatchKind.Magazine:
                    {
                        var mag = (Magazine)containerCollection;
                        PushStackSlot(stack, mag.Cartridges, containerCollection);
                        break;
                    }
                    case ContainerDispatchKind.CylinderMagazine:
                    {
                        var cyl = (CylinderMagazine)containerCollection;
                        PushStackSlot(stack, cyl.Cartridges, containerCollection);
                        PushSlotArray(stack, cyl.Camoras, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        break;
                    }
                    case ContainerDispatchKind.AmmoBox:
                    {
                        var ammoBox = (AmmoBox)containerCollection;
                        PushStackSlot(stack, ammoBox.Cartridges, containerCollection);
                        break;
                    }
                    case ContainerDispatchKind.SortingTable:
                    {
                        var table = (SortingTable)containerCollection;
                        PushGridArray(stack, table.Grids, containerCollection);
                        PushSlot(stack, table.BuildSlot, containerCollection, foldedSlot, overrideSlot, overrideSlotContent);
                        break;
                    }
                    default:
                    {
                        foreach (var container in containerCollection.Containers)
                        {
                            if (container == null || !container.MergesWithChildren() || ReferenceEquals(container, foldedSlot))
                                continue;

                            if (ReferenceEquals(container, overrideSlot))
                            {
                                if (overrideSlotContent != null) stack.Add(overrideSlotContent);
                                continue;
                            }

                            if (container is Slot s)
                            {
                                var contained = s.ContainedItem;
                                if (contained != null) stack.Add(contained);
                            }
                            else if (container is EFT.InventoryLogic.Grid g)
                            {
                                var col = g.ItemCollection;
                                if (col != null && col.Count > 0)
                                {
                                    foreach (var child in col.Keys)
                                    {
                                        if (child != null) stack.Add(child);
                                    }
                                }
                            }
                            else if (container is StackSlot ss)
                            {
                                var list = ss._items;
                                if (list != null)
                                {
                                    for (var i = 0; i < list.Count; i++)
                                    {
                                        var child = list[i];
                                        if (child != null) stack.Add(child);
                                    }
                                }
                            }
                            else
                            {
                                foreach (var child in container.Items)
                                {
                                    if (child != null) stack.Add(child);
                                }
                            }
                        }
                        break;
                    }
                }
            }

            __result = extraSize;
            Interlocked.Increment(ref CompoundExtraSizeFastCalls);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastCompoundExtraSize, ex, "CompoundItem.CalculateExtraSize");
            return true;
        }
        finally
        {
            if (stack.Count > baseCount)
            {
                stack.RemoveRange(baseCount, stack.Count - baseCount);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 8. FastUiBindableEvents (Wave 7B)
    //    Single-Bridge-Delegate architecture stored directly in each event's private backing field:
    //    - 0 -> 1 -> 0 subscribers: direct single-cast store/clear with ZERO heap allocations.
    //    - N >= 2 subscribers: atomically promotes backing field to hub.Bridge -> O(1) Add/Remove.
    //    - Zero ConditionalWeakTable entries -> zero Mono Boehm ephemeron retention cycles.
    //    - Never patches Invoke/Dispose/SelectionHandler/ResolutionChangedHandler -> 100% immune
    //      to Mono JIT inlining of tiny methods and async Task state machines.
    //    - Toggle-safe: remove_* always checks hubs even when toggled off, preserving LIFO order.
    // -------------------------------------------------------------------------

    private static void EnableUiBindableEventsFastPath(Harmony harmony)
    {
        try
        {
            // 8a. Diz.Binding.BindableEvent.Event_0 (backing: _onChange)
            var tBindable = typeof(BindableEvent);
            var fBindable = AccessTools.Field(tBindable, "_onChange");
            var mBindAdd = AccessTools.DeclaredMethod(tBindable, "add_" + nameof(BindableEvent.Event_0), new[] { typeof(Action) });
            var mBindRem = AccessTools.DeclaredMethod(tBindable, "remove_" + nameof(BindableEvent.Event_0), new[] { typeof(Action) });
            if (fBindable != null && fBindable.FieldType == typeof(Action) && mBindAdd != null && mBindRem != null)
            {
                _bindableEventField = AccessTools.FieldRefAccess<BindableEvent, Action>(fBindable);
                harmony.Patch(mBindAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(BindableEventAddPrefix))));
                harmony.Patch(mBindRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(BindableEventRemPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] BindableEvent.Event_0 members missing, skipping");
            }

            // 8b. EFT.UI.UICanvasScalerController.OnResolutionChanged (static backing: _onResolutionChanged)
            var tScaler = typeof(UICanvasScalerController);
            var fScaler = AccessTools.Field(tScaler, "_onResolutionChanged");
            var mScalerAdd = AccessTools.DeclaredMethod(tScaler, "add_" + nameof(UICanvasScalerController.OnResolutionChanged), new[] { typeof(Action) });
            var mScalerRem = AccessTools.DeclaredMethod(tScaler, "remove_" + nameof(UICanvasScalerController.OnResolutionChanged), new[] { typeof(Action) });
            if (fScaler != null && fScaler.FieldType == typeof(Action) && mScalerAdd != null && mScalerRem != null)
            {
                _resChangedField = AccessTools.StaticFieldRefAccess<Action>(fScaler);
                harmony.Patch(mScalerAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ResChangedAddPrefix))));
                harmony.Patch(mScalerRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ResChangedRemPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] UICanvasScalerController.OnResolutionChanged members missing, skipping");
            }

            // 8c. EFT.InventoryLogic.ItemController.ExamineEvent (backing: _examineEvent)
            var tCtrl = typeof(ItemController);
            var fExamine = AccessTools.Field(tCtrl, "_examineEvent");
            var mExamineAdd = AccessTools.DeclaredMethod(tCtrl, "add_" + nameof(ItemController.ExamineEvent), new[] { typeof(Action<ExamineItemEventArgs>) });
            var mExamineRem = AccessTools.DeclaredMethod(tCtrl, "remove_" + nameof(ItemController.ExamineEvent), new[] { typeof(Action<ExamineItemEventArgs>) });
            if (fExamine != null && fExamine.FieldType == typeof(Action<ExamineItemEventArgs>) && mExamineAdd != null && mExamineRem != null)
            {
                _examineEventField = AccessTools.FieldRefAccess<ItemController, Action<ExamineItemEventArgs>>(fExamine);
                harmony.Patch(mExamineAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ExamineEventAddPrefix))));
                harmony.Patch(mExamineRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ExamineEventRemPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] ItemController.ExamineEvent members missing, skipping");
            }

            // 8d. EFT.InventoryLogic.InventorySelectableItemContext.SelectionContextWrapper.OnItemSelected (backing: _onItemSelected)
            var tSelWrap = typeof(InventorySelectableItemContext.SelectionContextWrapper);
            var fSel = AccessTools.Field(tSelWrap, "_onItemSelected");
            var mSelAdd = AccessTools.DeclaredMethod(tSelWrap, "add_" + nameof(InventorySelectableItemContext.SelectionContextWrapper.OnItemSelected), new[] { typeof(Action<Item, bool>) });
            var mSelRem = AccessTools.DeclaredMethod(tSelWrap, "remove_" + nameof(InventorySelectableItemContext.SelectionContextWrapper.OnItemSelected), new[] { typeof(Action<Item, bool>) });
            if (fSel != null && fSel.FieldType == typeof(Action<Item, bool>) && mSelAdd != null && mSelRem != null)
            {
                _selectionEventField = AccessTools.FieldRefAccess<InventorySelectableItemContext.SelectionContextWrapper, Action<Item, bool>>(fSel);
                harmony.Patch(mSelAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(SelectionEventAddPrefix))));
                harmony.Patch(mSelRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(SelectionEventRemPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] SelectionContextWrapper.OnItemSelected members missing, skipping");
            }

            // 8e. EFT.InventoryLogic.ItemContext.OnDisposed (backing: _onDisposed)
            var tCtx = typeof(ItemContext);
            var fDisposed = AccessTools.Field(tCtx, "_onDisposed");
            var mDisposedAdd = AccessTools.DeclaredMethod(tCtx, "add_" + nameof(ItemContext.OnDisposed), new[] { typeof(Action) });
            var mDisposedRem = AccessTools.DeclaredMethod(tCtx, "remove_" + nameof(ItemContext.OnDisposed), new[] { typeof(Action) });
            if (fDisposed != null && fDisposed.FieldType == typeof(Action) && mDisposedAdd != null && mDisposedRem != null)
            {
                _itemContextDisposedField = AccessTools.FieldRefAccess<ItemContext, Action>(fDisposed);
                harmony.Patch(mDisposedAdd, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ItemContextDisposedAddPrefix))));
                harmony.Patch(mDisposedRem, prefix: new HarmonyMethod(AccessTools.Method(typeof(MenuUiOpt), nameof(ItemContextDisposedRemPrefix))));
            }
            else
            {
                _log?.LogWarning("[MenuUiOpt] ItemContext.OnDisposed members missing, skipping");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MenuUiOpt] FastUiBindableEvents skipped: {ex.Message}");
        }
    }

    private static void UnsealAll<TDelegate>(List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>? sealedHubs)
        where TDelegate : Delegate
    {
        if (sealedHubs == null) return;
        for (var i = 0; i < sealedHubs.Count; i++)
        {
            sealedHubs[i].Hub.List.Unseal();
        }
    }

    private static bool TryGetOrSealHub<TDelegate>(
        IEventHub<TDelegate> embeddedHub,
        ref List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>? sealedHubs,
        out TDelegate[]? snap) where TDelegate : Delegate
    {
        if (sealedHubs != null)
        {
            for (var i = 0; i < sealedHubs.Count; i++)
            {
                if (ReferenceEquals(sealedHubs[i].Hub, embeddedHub))
                {
                    snap = sealedHubs[i].Snap;
                    return true;
                }
            }
        }

        if (!embeddedHub.List.TrySealAndSnapshot(out snap))
        {
            return false;
        }

        sealedHubs ??= new List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>(2);
        sealedHubs.Add((embeddedHub, snap));
        return true;
    }

    private static bool SubscribeIntoBacking<TDelegate>(
        ref TDelegate backing,
        TDelegate? value,
        Func<IEventHub<TDelegate>> createHub,
        out bool promoted) where TDelegate : Delegate
    {
        promoted = false;
        if (value == null) return false;

        while (true)
        {
            TDelegate? cur = Volatile.Read(ref backing);

            // Fast path 1 (0 -> 1): store single subscriber directly with zero allocations.
            if (cur == null)
            {
                if (Interlocked.CompareExchange(ref backing, value, null!) == null)
                {
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
                continue;
            }

            // Fast path 2 (already promoted single-cast bridge): O(1) add directly into the hub.
            // ReferenceEquals guards against multicast [..., hub.Bridge] whose Target is the tail hub.
            if (cur.Target is IEventHub<TDelegate> directHub && ReferenceEquals(cur, directHub.Bridge))
            {
                if (directHub.List.TryAdd(value))
                {
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
                Thread.Yield();
                continue;
            }

            // Transition / mixed path:
            // Only fast-append into an existing hub when it sits at the TAIL of the invocation list
            // (preserving strict FIFO order). If vanilla delegates trail an earlier hub (after Off->On),
            // seal embedded hubs and flatten all elements in exact order into a fresh hub, then CAS
            // backing back to hub.Bridge so FIFO/LIFO stays exact with zero TOCTOU loss/resurrection.
            var existingList = cur.GetInvocationList();
            int lastIdx = existingList.Length - 1;
            if (lastIdx >= 0
                && existingList[lastIdx].Target is IEventHub<TDelegate> tailHub
                && ReferenceEquals(existingList[lastIdx], tailHub.Bridge))
            {
                if (tailHub.List.TryAdd(value))
                {
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
                Thread.Yield();
                continue;
            }

            // Promote 1 -> 2 (or flatten mixed multicast -> single clean hub) atomically into hub.Bridge.
            List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>? sealedHubs = null;
            bool committed = false;
            try
            {
                var hub = createHub();
                bool sealFailed = false;
                for (var i = 0; i < existingList.Length; i++)
                {
                    var entry = existingList[i];
                    if (entry.Target is IEventHub<TDelegate> embeddedHub && ReferenceEquals(entry, embeddedHub.Bridge))
                    {
                        if (!TryGetOrSealHub(embeddedHub, ref sealedHubs, out var snap))
                        {
                            sealFailed = true;
                            break;
                        }
                        if (snap != null)
                        {
                            for (var j = 0; j < snap.Length; j++)
                                hub.List.Add(snap[j]);
                        }
                    }
                    else if (entry is TDelegate d)
                    {
                        hub.List.Add(d);
                    }
                }

                if (sealFailed)
                {
                    UnsealAll(sealedHubs);
                    sealedHubs = null;
                    Thread.Yield();
                    continue;
                }

                hub.List.Add(value);

                if (ReferenceEquals(Interlocked.CompareExchange(ref backing, hub.Bridge, cur), cur))
                {
                    committed = true;
                    // Leave detached hubs permanently sealed with their frozen snapshot intact until GC
                    // so any in-flight or re-entrant multicast invocation still dispatches every subscriber.
                    promoted = true;
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
            }
            finally
            {
                if (!committed)
                {
                    UnsealAll(sealedHubs);
                }
            }
        }
    }

    // Runs even when GateFastUiBindableEvents is false so subscribers registered while enabled
    // are always removed cleanly without leaking (and LIFO order vs vanilla subscribers is preserved).
    private static bool UnsubscribeFromBacking<TDelegate>(
        ref TDelegate backing,
        TDelegate? value) where TDelegate : Delegate
    {
        if (value == null) return false;

        while (true)
        {
            TDelegate? cur = Volatile.Read(ref backing);
            if (cur == null) return false;

            // Fast path 1: backing is single-cast hub.Bridge -> O(1) remove.
            // ReferenceEquals prevents multicast [vanillaA, hub.Bridge] from swallowing vanillaA removals.
            if (cur.Target is IEventHub<TDelegate> directHub && ReferenceEquals(cur, directHub.Bridge))
            {
                if (directHub.List.TryRemove(value, out _))
                {
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
                Thread.Yield();
                continue;
            }

            // Fast path 2 (1 -> 0): exact single-cast removal with zero allocations.
            if (cur.Equals(value))
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref backing, null!, cur), cur))
                {
                    Interlocked.Increment(ref UiBindableEventOps);
                    return false;
                }
                continue;
            }

            // Mixed multicast path: walk back-to-front (LIFO, matching Delegate.Remove).
            var list = cur.GetInvocationList();
            if (list.Length <= 1)
            {
                return false;
            }

            bool hasAnyHub = false;
            for (var i = 0; i < list.Length; i++)
            {
                if (list[i].Target is IEventHub<TDelegate> h && ReferenceEquals(list[i], h.Bridge))
                {
                    hasAnyHub = true;
                    break;
                }
            }

            if (!hasAnyHub)
            {
                // Apply vanilla Delegate.Remove atomically against `cur` inside the loop so a
                // concurrent SubscribeIntoBacking promotion into a hub cannot cause a lost unsubscribe.
                var afterVanilla = Delegate.Remove(cur, value) as TDelegate;
                if (ReferenceEquals(afterVanilla, cur)
                    || ReferenceEquals(Interlocked.CompareExchange(ref backing, afterVanilla!, cur), cur))
                {
                    return false;
                }
                continue;
            }

            // If `value` itself is multicast on a mixed list, a contiguous subsequence could span a
            // hub/vanilla boundary: seal embedded hubs, flatten in exact order, apply Delegate.Remove,
            // and CAS atomically against `cur`.
            var valueList = MulticastDelegateHelper.GetMulticastListOrNull(value);
            if (valueList != null)
            {
                List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>? sealedHubs = null;
                bool multiCommitted = false;
                try
                {
                    var snapsPerSlot = new TDelegate[]?[list.Length];
                    var flatLen = 0;
                    bool sealFailed = false;
                    for (var i = 0; i < list.Length; i++)
                    {
                        var entry = list[i];
                        if (entry.Target is IEventHub<TDelegate> h && ReferenceEquals(entry, h.Bridge))
                        {
                            if (!TryGetOrSealHub(h, ref sealedHubs, out var snap))
                            {
                                sealFailed = true;
                                break;
                            }
                            snapsPerSlot[i] = snap;
                            if (snap != null) flatLen += snap.Length;
                        }
                        else
                        {
                            flatLen++;
                        }
                    }

                    if (sealFailed)
                    {
                        UnsealAll(sealedHubs);
                        sealedHubs = null;
                        Thread.Yield();
                        continue;
                    }

                    TDelegate? flattened = null;
                    if (flatLen > 0)
                    {
                        var flat = new Delegate[flatLen];
                        var dst = 0;
                        for (var i = 0; i < list.Length; i++)
                        {
                            var entry = list[i];
                            if (entry.Target is IEventHub<TDelegate> h && ReferenceEquals(entry, h.Bridge))
                            {
                                var snap = snapsPerSlot[i];
                                if (snap != null)
                                {
                                    for (var j = 0; j < snap.Length; j++)
                                        flat[dst++] = snap[j];
                                }
                            }
                            else
                            {
                                flat[dst++] = entry;
                            }
                        }
                        flattened = (TDelegate?)Delegate.Combine(flat);
                    }

                    TDelegate? afterRemove = flattened != null ? (TDelegate?)Delegate.Remove(flattened, value) : null;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref backing, afterRemove!, cur), cur))
                    {
                        multiCommitted = true;
                        Interlocked.Increment(ref UiBindableEventOps);
                        return false;
                    }
                }
                finally
                {
                    if (!multiCommitted)
                    {
                        UnsealAll(sealedHubs);
                    }
                }

                continue;
            }

            // Single-cast removal on a mixed multicast list: walk back-to-front (LIFO).
            // Never delegate back to vanilla Delegate.Remove here (TOCTOU race with concurrent flattening).
            bool retry = false;
            for (var i = list.Length - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (entry.Target is IEventHub<TDelegate> hub && ReferenceEquals(entry, hub.Bridge))
                {
                    if (!hub.List.TryRemove(value, out bool removed))
                    {
                        retry = true;
                        break;
                    }
                    if (removed)
                    {
                        Interlocked.Increment(ref UiBindableEventOps);
                        return false;
                    }
                }
                else if (entry.Equals(value))
                {
                    var remaining = new Delegate[list.Length - 1];
                    var dst = 0;
                    for (var j = 0; j < list.Length; j++)
                    {
                        if (j != i) remaining[dst++] = list[j];
                    }
                    TDelegate? rebuilt = remaining.Length > 0 ? (TDelegate?)Delegate.Combine(remaining) : null;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref backing, rebuilt!, cur), cur))
                    {
                        Interlocked.Increment(ref UiBindableEventOps);
                        return false;
                    }
                    retry = true;
                    break;
                }
            }

            if (retry)
            {
                Thread.Yield();
                continue;
            }

            return false;
        }
    }

    private static void DetachHubFromBacking<TDelegate>(ref TDelegate backing) where TDelegate : Delegate
    {
        while (true)
        {
            TDelegate? cur = Volatile.Read(ref backing);
            if (cur == null) return;

            if (cur.Target is IEventHub<TDelegate> singleHub && ReferenceEquals(cur, singleHub.Bridge))
            {
                if (!singleHub.List.TrySealAndSnapshot(out var snap))
                {
                    Thread.Yield();
                    continue;
                }

                bool committed = false;
                try
                {
                    TDelegate? combined = snap != null ? (TDelegate?)Delegate.Combine(snap) : null;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref backing, combined!, cur), cur))
                    {
                        committed = true;
                        // Leave singleHub permanently sealed with its frozen snapshot intact until GC.
                        return;
                    }
                }
                finally
                {
                    if (!committed)
                    {
                        singleHub.List.Unseal();
                    }
                }

                continue;
            }

            var list = cur.GetInvocationList();
            bool hasAnyHub = false;
            for (var i = 0; i < list.Length; i++)
            {
                if (list[i].Target is IEventHub<TDelegate> h && ReferenceEquals(list[i], h.Bridge))
                {
                    hasAnyHub = true;
                    break;
                }
            }

            if (!hasAnyHub) return;

            List<(IEventHub<TDelegate> Hub, TDelegate[]? Snap)>? sealedHubs = null;
            bool mixedCommitted = false;
            try
            {
                var snapsPerSlot = new TDelegate[]?[list.Length];
                var newLen = 0;
                bool sealFailed = false;
                for (var i = 0; i < list.Length; i++)
                {
                    var entry = list[i];
                    if (entry.Target is IEventHub<TDelegate> h && ReferenceEquals(entry, h.Bridge))
                    {
                        if (!TryGetOrSealHub(h, ref sealedHubs, out var snap))
                        {
                            sealFailed = true;
                            break;
                        }
                        snapsPerSlot[i] = snap;
                        if (snap != null) newLen += snap.Length;
                    }
                    else
                    {
                        newLen++;
                    }
                }

                if (sealFailed)
                {
                    UnsealAll(sealedHubs);
                    sealedHubs = null;
                    Thread.Yield();
                    continue;
                }

                TDelegate? rebuilt = null;
                if (newLen > 0)
                {
                    var merged = new Delegate[newLen];
                    var dst = 0;
                    for (var i = 0; i < list.Length; i++)
                    {
                        var entry = list[i];
                        if (entry.Target is IEventHub<TDelegate> h && ReferenceEquals(entry, h.Bridge))
                        {
                            var snap = snapsPerSlot[i];
                            if (snap != null)
                            {
                                for (var j = 0; j < snap.Length; j++)
                                    merged[dst++] = snap[j];
                            }
                        }
                        else
                        {
                            merged[dst++] = entry;
                        }
                    }
                    rebuilt = (TDelegate?)Delegate.Combine(merged);
                }

                if (ReferenceEquals(Interlocked.CompareExchange(ref backing, rebuilt!, cur), cur))
                {
                    mixedCommitted = true;
                    // Leave detached hubs permanently sealed with their frozen snapshots intact until GC.
                    return;
                }
            }
            finally
            {
                if (!mixedCommitted)
                {
                    UnsealAll(sealedHubs);
                }
            }
        }
    }

    private static void DetachLiveInstanceHubs<TOwner, TDelegate>(
        WeakOwnerSet<TOwner> owners,
        AccessTools.FieldRef<TOwner, TDelegate>? fieldRef)
        where TOwner : class
        where TDelegate : Delegate
    {
        var live = owners.DrainLive();
        if (fieldRef == null || live.Count == 0) return;

        var seen = new HashSet<TOwner>(ReferenceEqualityComparer<TOwner>.Instance);
        for (int i = 0; i < live.Count; i++)
        {
            var owner = live[i];
            if (!seen.Add(owner)) continue;
            try
            {
                DetachHubFromBacking(ref fieldRef(owner));
            }
            catch
            {
                // Best-effort teardown on shutdown.
            }
        }
    }

    private static void ReattachLiveWishlistManagers()
    {
        var live = _trackedWishlistManagers.DrainLive();
        if (live.Count == 0) return;

        var seen = new HashSet<WishlistManager>(ReferenceEqualityComparer<WishlistManager>.Instance);
        for (int i = 0; i < live.Count; i++)
        {
            var mgr = live[i];
            if (!seen.Add(mgr) || !_wishlistHubs.TryGetValue(mgr, out var hub)) continue;
            try
            {
                var addSnap = hub.OnAdd.Snapshot();
                if (addSnap != null)
                {
                    for (int j = 0; j < addSnap.Length; j++) mgr.OnAddInWishlist += addSnap[j];
                    hub.OnAdd.Clear();
                }
                var remSnap = hub.OnRemove.Snapshot();
                if (remSnap != null)
                {
                    for (int j = 0; j < remSnap.Length; j++) mgr.OnRemoveFromWishlist += remSnap[j];
                    hub.OnRemove.Clear();
                }
                var chgSnap = hub.OnChange.Snapshot();
                if (chgSnap != null)
                {
                    for (int j = 0; j < chgSnap.Length; j++) mgr.OnChangeGroup += chgSnap[j];
                    hub.OnChange.Clear();
                }
            }
            catch
            {
                // Best-effort teardown on shutdown.
            }
        }
    }

    private sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private static bool BindableEventAddPrefix(BindableEvent __instance, Action? value)
    {
        if (!_initialized || !RuntimeGate.GateFastUiBindableEvents) return true;
        var fieldRef = _bindableEventField;
        if (fieldRef == null) return true;
        try
        {
            bool res = SubscribeIntoBacking(ref fieldRef(__instance), value, CreateActionHub, out bool promoted);
            if (promoted) _promotedBindables.Track(__instance);
            return res;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "BindableEvent.add_Event_0");
            return true;
        }
    }

    private static bool BindableEventRemPrefix(BindableEvent __instance, Action? value)
    {
        if (!_initialized || _uiBindableEventsRemoveFailed) return true;
        var fieldRef = _bindableEventField;
        if (fieldRef == null) return true;
        try
        {
            return UnsubscribeFromBacking(ref fieldRef(__instance), value);
        }
        catch (Exception ex)
        {
            _uiBindableEventsRemoveFailed = true;
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "BindableEvent.remove_Event_0");
            return true;
        }
    }

    private static bool ResChangedAddPrefix(Action? value)
    {
        if (!_initialized || !RuntimeGate.GateFastUiBindableEvents) return true;
        var fieldRef = _resChangedField;
        if (fieldRef == null) return true;
        try
        {
            return SubscribeIntoBacking(ref fieldRef(), value, CreateActionHub, out _);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "UICanvasScalerController.add_OnResolutionChanged");
            return true;
        }
    }

    private static bool ResChangedRemPrefix(Action? value)
    {
        if (!_initialized || _uiBindableEventsRemoveFailed) return true;
        var fieldRef = _resChangedField;
        if (fieldRef == null) return true;
        try
        {
            return UnsubscribeFromBacking(ref fieldRef(), value);
        }
        catch (Exception ex)
        {
            _uiBindableEventsRemoveFailed = true;
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "UICanvasScalerController.remove_OnResolutionChanged");
            return true;
        }
    }

    private static bool ExamineEventAddPrefix(ItemController __instance, Action<ExamineItemEventArgs>? value)
    {
        if (!_initialized || !RuntimeGate.GateFastUiBindableEvents) return true;
        var fieldRef = _examineEventField;
        if (fieldRef == null) return true;
        try
        {
            bool res = SubscribeIntoBacking(ref fieldRef(__instance), value, CreateExamineHub, out bool promoted);
            if (promoted) _promotedItemControllers.Track(__instance);
            return res;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "ItemController.add_ExamineEvent");
            return true;
        }
    }

    private static bool ExamineEventRemPrefix(ItemController __instance, Action<ExamineItemEventArgs>? value)
    {
        if (!_initialized || _uiBindableEventsRemoveFailed) return true;
        var fieldRef = _examineEventField;
        if (fieldRef == null) return true;
        try
        {
            return UnsubscribeFromBacking(ref fieldRef(__instance), value);
        }
        catch (Exception ex)
        {
            _uiBindableEventsRemoveFailed = true;
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "ItemController.remove_ExamineEvent");
            return true;
        }
    }

    private static bool SelectionEventAddPrefix(
        InventorySelectableItemContext.SelectionContextWrapper __instance,
        Action<Item, bool>? value)
    {
        if (!_initialized || !RuntimeGate.GateFastUiBindableEvents) return true;
        var fieldRef = _selectionEventField;
        if (fieldRef == null) return true;
        try
        {
            bool res = SubscribeIntoBacking(ref fieldRef(__instance), value, CreateSelectionHub, out bool promoted);
            if (promoted) _promotedSelectionWrappers.Track(__instance);
            return res;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "SelectionContextWrapper.add_OnItemSelected");
            return true;
        }
    }

    private static bool SelectionEventRemPrefix(
        InventorySelectableItemContext.SelectionContextWrapper __instance,
        Action<Item, bool>? value)
    {
        if (!_initialized || _uiBindableEventsRemoveFailed) return true;
        var fieldRef = _selectionEventField;
        if (fieldRef == null) return true;
        try
        {
            return UnsubscribeFromBacking(ref fieldRef(__instance), value);
        }
        catch (Exception ex)
        {
            _uiBindableEventsRemoveFailed = true;
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "SelectionContextWrapper.remove_OnItemSelected");
            return true;
        }
    }

    private static bool ItemContextDisposedAddPrefix(ItemContext __instance, Action? value)
    {
        if (!_initialized || !RuntimeGate.GateFastUiBindableEvents) return true;
        var fieldRef = _itemContextDisposedField;
        if (fieldRef == null) return true;
        try
        {
            bool res = SubscribeIntoBacking(ref fieldRef(__instance), value, CreateActionHub, out bool promoted);
            if (promoted) _promotedItemContexts.Track(__instance);
            return res;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "ItemContext.add_OnDisposed");
            return true;
        }
    }

    private static bool ItemContextDisposedRemPrefix(ItemContext __instance, Action? value)
    {
        if (!_initialized || _uiBindableEventsRemoveFailed) return true;
        var fieldRef = _itemContextDisposedField;
        if (fieldRef == null) return true;
        try
        {
            return UnsubscribeFromBacking(ref fieldRef(__instance), value);
        }
        catch (Exception ex)
        {
            _uiBindableEventsRemoveFailed = true;
            RuntimeGate.Fail(Settings.FastUiBindableEvents, ex, "ItemContext.remove_OnDisposed");
            return true;
        }
    }
}
