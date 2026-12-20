using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Wave 2 Bot AI performance and memory optimizations (active on Solo, FIKA Host, and FIKA Headless):
///
/// 2A. Bot Cover-Point Graph Search Optimization (<see cref="RuntimeGate.GateOptimizeBotCoverSearch"/>):
///   - <see cref="CoverFindGraphSearchData.GetCover"/>: replaces O(N^2) <c>NetCalcSortedList</c>,
///     dual <c>HashSet&lt;int&gt;</c>, 500-deep recursion, per-node <c>GroupPointSearchData</c> +
///     <c>DebugCoverFindGraphSearchData</c> heap allocations, <c>Enum.HasFlag</c> boxing, and
///     <c>IEnumerable&lt;Vector3&gt;</c> enumerator boxing with an iterative search over reusable
///     <see cref="CoverMaxHeap{T}"/> + <see cref="GenerationVisitedSet"/>, preserving 100% bit-exact
///     vanilla semantics and quirks.
///   - <see cref="CoverFindGraphFunc.GetClosestPoint"/>: replaces O(N^2) <c>NetCalcSortedList</c>,
///     1000-deep recursion, per-node allocations, and unconditional <c>new StringBuilder()</c> with an
///     iterative search preserving exact <c>_checked</c>-only duplicate pops, <c>_iteration</c> counts,
///     <c>_safeCover</c> selection, and unrestricted retry pass.
///   - <see cref="PointsSearchHelper"/> (<c>CanIHide</c>, <c>CanIHideFromPos</c>,
///     <c>IsDangerPositionFarEnough</c>): eliminates <c>HashSet&lt;Vector3&gt;.Enumerator</c> boxing
///     and per-call <c>CG_CanIHideFromPos</c> closure / <c>Func&lt;bool&gt;</c> allocations for all
///     callers.
///   - <see cref="BotCoversData.CarePositions"/>: pre-filters danger positions against
///     <c>MAX_DANGER_CARE_DIST_SQRT</c> before insertion, eliminating the <c>CG_CarePositions</c>
///     closure + <c>Predicate&lt;Vector3&gt;</c> allocation and second <c>RemoveWhere</c> pass.
///   - <see cref="CoverSearchData.RefreshCollectionInfo"/>: reuses a single disabled
///     <see cref="DebugCoverPointsLoggerCollector"/> when <c>!AILogger.Instance.IsTraceEnable()</c>.
///
/// 2B. AI Controller Dead-Bot Leak Fix (<see cref="RuntimeGate.GateFixAiControllerDeadBotLeak"/>):
///   - <see cref="AICoreController.Update"/> Prefix + <see cref="AICoreController.Clear"/> Postfix:
///     removes pending dead/despawned agents from <c>_listAgents</c> and clears <c>_listToDel</c> so
///     dead bot brains and players are not pinned in memory and re-hashed every frame.
/// </summary>
internal static class BotCoverSearchOpt
{
    private const float LowestAngCoverCos = 0.1736482f;
    private const float BestSafeCoverSqrDist = 49f;

    private enum PowerMode
    {
        DefaultBase,
        DefaultPrefDist,
        UnknownSubclass,
        ShootToCoverToBot,
        DistToBotAndToCenter,
        DistToCenter,
        CloserToSelectedPoint,
    }

    private struct PowerContext
    {
        public PowerMode Mode;
        public Vector3 BotPos;
        public Vector3 CenterPos;
        public bool CheckClosestFriend;
        public Vector3 CloseFriendPos;
        public float CloseFriendDist;
        public float PrefDist;
        public bool RecentEnemy;
        public bool IsHideShootType;
        public bool DependsYDistToBot;
        public float DefenceLevelShift;
        public bool HasPointToBeClose;
        public Vector3 PointToBeClose;
        public float MaxYDiffToProtect;
        public float GoodDistToPoint;
    }

    internal static long CoverSearchesFast;
    internal static long ClosestSearchesFast;
    internal static long CarePositionsFast;
    internal static long DisabledCollectorsReused;
    internal static long DeadBotAgentsReclaimed;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;

    // Main-thread-only reusable search buffers (kept separate so CoverSearch and ClosestPoint
    // cannot clobber each other; guarded by re-entrancy flags).
    private static readonly CoverMaxHeap<GroupPoint> _coverHeap = new(CoverMaxHeap<GroupPoint>.DefaultInitialCapacity);
    private static readonly GenerationVisitedSet _coverSeen = new(GenerationVisitedSet.DefaultInitialCapacity);
    private static bool _inCoverSearch;

    private static readonly CoverMaxHeap<GroupPoint> _closestHeap = new(CoverMaxHeap<GroupPoint>.DefaultInitialCapacity);
    private static readonly GenerationVisitedSet _closestChecked = new(GenerationVisitedSet.DefaultInitialCapacity);
    private static bool _inClosestSearch;

    private static DebugCoverPointsLoggerCollector? _disabledCollector;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
        {
            return;
        }

        _log = log;

        int patched = 0;
        if (PatchMethod(
                harmony,
                typeof(CoverFindGraphSearchData),
                nameof(CoverFindGraphSearchData.GetCover),
                new[] { typeof(CoverSearchData) },
                prefix: nameof(GetCoverPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(CoverFindGraphFunc),
                nameof(CoverFindGraphFunc.GetClosestPoint),
                new[]
                {
                    typeof(BotOwner),
                    typeof(Vector3),
                    typeof(bool),
                    typeof(Func<GroupPoint, bool>),
                    typeof(bool),
                    typeof(int),
                },
                prefix: nameof(GetClosestPointPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(PointsSearchHelper),
                nameof(PointsSearchHelper.CanIHide),
                new[]
                {
                    typeof(Vector3),
                    typeof(Vector3),
                    typeof(IEnumerable<Vector3>),
                    typeof(float),
                    typeof(bool),
                    typeof(bool),
                },
                prefix: nameof(CanIHidePrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(PointsSearchHelper),
                nameof(PointsSearchHelper.CanIHideFromPos),
                new[]
                {
                    typeof(Vector3),
                    typeof(Vector3),
                    typeof(float),
                    typeof(bool),
                    typeof(bool),
                    typeof(Vector3),
                },
                prefix: nameof(CanIHideFromPosPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(PointsSearchHelper),
                nameof(PointsSearchHelper.IsDangerPositionFarEnough),
                new[]
                {
                    typeof(Vector3),
                    typeof(IEnumerable<Vector3>),
                    typeof(float),
                },
                prefix: nameof(IsDangerPositionFarEnoughPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(BotCoversData),
                nameof(BotCoversData.CarePositions),
                Type.EmptyTypes,
                prefix: nameof(CarePositionsPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(CoverSearchData),
                nameof(CoverSearchData.RefreshCollectionInfo),
                Type.EmptyTypes,
                prefix: nameof(RefreshCollectionInfoPrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(AICoreController),
                nameof(AICoreController.Update),
                Type.EmptyTypes,
                prefix: nameof(AiCoreControllerUpdatePrefix)))
        {
            patched++;
        }

        if (PatchMethod(
                harmony,
                typeof(AICoreController),
                nameof(AICoreController.Clear),
                Type.EmptyTypes,
                postfix: nameof(AiCoreControllerClearPostfix)))
        {
            patched++;
        }

        _initialized = true;

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[BotCoverSearchOpt] Installed {patched}/9 Harmony hooks.");
        }
    }

    public static void Apply()
    {
        if (!_initialized)
        {
            return;
        }

        if (!RuntimeGate.GateOptimizeBotCoverSearch && !_inCoverSearch && !_inClosestSearch)
        {
            ReleaseSearchBuffers();
        }
    }

    public static void OnRaidEnd()
    {
        _inCoverSearch = false;
        _inClosestSearch = false;
        ReleaseSearchBuffers();
    }

    public static void Shutdown()
    {
        _initialized = false;
        OnRaidEnd();
        _log = null;
    }

    private static void ReleaseSearchBuffers()
    {
        _coverHeap.ClearAndRelease();
        _coverSeen.Release();
        _closestHeap.ClearAndRelease();
        _closestChecked.Release();
        _disabledCollector = null;
    }

    private static bool PatchMethod(
        Harmony harmony,
        Type targetType,
        string methodName,
        Type[] parameterTypes,
        string? prefix = null,
        string? postfix = null)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(targetType, methodName, parameterTypes);
            if (target == null)
            {
                _log?.LogWarning($"[BotCoverSearchOpt] Target {targetType.Name}.{methodName} not found, skipping hook.");
                return false;
            }

            HarmonyMethod? pre = prefix != null
                ? new HarmonyMethod(AccessTools.Method(typeof(BotCoverSearchOpt), prefix))
                : null;
            HarmonyMethod? post = postfix != null
                ? new HarmonyMethod(AccessTools.Method(typeof(BotCoverSearchOpt), postfix))
                : null;
            harmony.Patch(target, prefix: pre, postfix: post);
            return true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[BotCoverSearchOpt] Failed to patch {targetType.Name}.{methodName}: {ex.Message}");
            return false;
        }
    }

    // =========================================================================
    // Shared bot precondition guard (matches vanilla CoverFindGraphFunc.GetStartPoint)
    // =========================================================================

    /// <summary>
    /// Verifies that a bot is active and has initialized voxel/cover/profile state before
    /// entering the optimized cover search path. Vanilla callers such as
    /// <c>BotsController.OnGrenadeThrow</c>, <c>BotOwner.OnBodyBotDead</c>, and
    /// <c>BotsGroup.OnSmokeGrenade</c> can reach <c>BotsGroup.AddPointToSearch</c>
    /// (which silently catches exceptions) for <c>PreActive</c>/<c>ActiveFail</c> bots whose
    /// <c>VoxelesPersonalData._data</c> is still null; returning <c>false</c> lets vanilla
    /// handle those bots untouched without falsely tripping <see cref="RuntimeGate.Fail"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBotReadyForFastCoverSearch(BotOwner? owner)
    {
        if (owner == null
            || owner.BotState != EBotState.Active
            || owner.StartCorePoint == null
            || owner.Memory == null
            || owner.Memory.BotCurrentCoverInfo == null
            || owner.VoxelesPersonalData == null
            || owner.GetPlayer == null
            || owner.Profile?.Info?.Settings == null)
        {
            return false;
        }

        AICoversData? coversData = owner.VoxelesPersonalData._data;
        return coversData != null && coversData.Voxels != null;
    }

    // =========================================================================
    // 2A-1. CoverFindGraphSearchData.GetCover(CoverSearchData data)
    // =========================================================================

    private static bool GetCoverPrefix(
        CoverFindGraphSearchData __instance,
        CoverSearchData? data,
        ref CustomNavigationPoint? __result,
        bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || !RuntimeGate.GateOptimizeBotCoverSearch
            || !RuntimeGate.IsMainThread
            || _inCoverSearch)
        {
            return true;
        }

        if (__instance == null
            || data == null
            || data.Bot is not BotCoverSearchInfo botInfo
            || !IsBotReadyForFastCoverSearch(botInfo._owner)
            || botInfo._owner.Settings == null
            || botInfo._owner.LookSensor == null
            || data.CarePositions == null)
        {
            return true;
        }

        if ((AICoversLogger.Instance != null && AICoversLogger.Instance.IsTraceEnable())
            || (AILogger.Instance != null && AILogger.Instance.IsTraceEnable()))
        {
            return true;
        }

        var core = BotInternalSettingsController.Core;
        BotSettingsComponents? botSettings = botInfo.Settings;
        if (core == null || botSettings == null || botSettings.Cover == null)
        {
            return true;
        }

        // Run unmodified vanilla GetStartPoint outside EngineFixes' RuntimeGate.Fail boundary
        // so any vanilla voxel/graph exception propagates straight to the caller's handler
        // (e.g. BotsGroup.AddPointToSearch) without permanently disabling OptimizeBotCoverSearch.
        GroupPoint? startPoint = CoverFindGraphFunc.GetStartPoint(botInfo, data.CenterPos, out _);
        if (startPoint == null)
        {
            return true;
        }

        try
        {
            if (botInfo._lastDebug != null)
            {
                botInfo._lastDebug = null;
            }

            _inCoverSearch = true;
            try
            {
                __result = RunGetCoverFast(data, botInfo, botSettings, core, startPoint);
                CoverSearchesFast++;
                return false;
            }
            finally
            {
                _inCoverSearch = false;
                _coverHeap.Clear();
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "CoverFindGraphSearchData.GetCover");
            return true;
        }
    }

    private static CustomNavigationPoint? RunGetCoverFast(
        CoverSearchData data,
        BotCoverSearchInfo botInfo,
        BotSettingsComponents botSettings,
        BotGlobalsCoreSettings core,
        GroupPoint startPoint)
    {
        var coverSettings = botSettings.Cover;
        Vector3 centerPos = data.CenterPos;
        Vector3 botPos = botInfo.Position;
        int botId = botInfo.Id;
        WildSpawnType botType = botInfo.Type;
        bool isAssault = botType == WildSpawnType.assault || botType == WildSpawnType.assaultGroup;
        bool isMarksman = botType == WildSpawnType.marksman;
        bool deleteBehindEnemies = coverSettings.DELETE_POINTS_BEHIND_ENEMIES;
        int maxPointsTotal = core.MAX_POINS_CHECK_TOTAL;
        int maxPointsRay = core.MAX_POINS_CHECK_RAY;

        HashSet<Vector3> carePositions = data.CarePositions;
        ECheckSHootHide checkShootHide = data.CheckShootHide;
        CoverShootType shootType = data.shootType;
        ShootToPoint? shoot2Point = data.Shoot2Point;
        float minSDistToCarePos = data.MinSDistToCarePos;
        bool useLineCastToCover = data.UseLineCastToCover;
        bool useAngCastToCover = data.UseAngCastToCover;
        LayerMask lookSensorMask = botInfo.LookSensorMask;
        EnemyInfo? goalEnemy = botInfo.GoalEnemy;

        PowerContext powerCtx = BuildPowerContext(data, coverSettings, core, botPos, centerPos, shootType, goalEnemy);

        _coverSeen.Reset();
        _coverHeap.Clear();

        // Exact vanilla start-point double-check quirk (CoverFindGraphSearchData.cs:27-29, 85):
        // mark startPoint seen and push onto _coverHeap, then check startPoint first WITHOUT
        // popping it so TryDropExtraPlacements sees Count == 1 and startPoint remains in the heap
        // to be popped and checked again when it reaches the top if step 1 fails.
        _coverSeen.TryAdd(startPoint.Id);
        float startPower = CalcPower(data, in powerCtx, startPoint);
        _coverHeap.Push(startPoint, startPower);

        GroupPoint curPoint = startPoint;

        while (true)
        {
            data.PointsCheckedTotal++;
            if (!BotCoverSearchMath.IsWithinCoverCheckBudgets(
                    data.PointsCheckedTotal,
                    maxPointsTotal,
                    data.PointsCheckedRay,
                    maxPointsRay))
            {
                return null;
            }

            bool isGood = IsPointGoodFast(
                data,
                botInfo,
                botSettings,
                curPoint,
                botId,
                botPos,
                isAssault,
                isMarksman,
                deleteBehindEnemies,
                carePositions,
                checkShootHide,
                shootType,
                shoot2Point,
                minSDistToCarePos,
                useLineCastToCover,
                useAngCastToCover,
                lookSensorMask,
                goalEnemy,
                out bool canIShootToEnemy);

            // Vanilla calls TryDropExtraPlacements(_list.Count) right after IsPointGood, before returning or expanding.
            data.TryDropExtraPlacements(_coverHeap.Count);

            if (isGood)
            {
                CustomNavigationPoint navPoint = curPoint.GetById(botId);
                navPoint.CanIShootToEnemy = canIShootToEnemy;
                return navPoint;
            }

            List<GroupPointWay> ways = curPoint.NeighbourhoodsWays;
            int wayCount = ways.Count;
            for (int i = 0; i < wayCount; i++)
            {
                GroupPoint target = ways[i].Target;
                if (_coverSeen.TryAdd(target.Id))
                {
                    _coverHeap.Push(target, CalcPower(data, in powerCtx, target));
                }
            }

            if (_coverHeap.Count == 0)
            {
                return null;
            }

            curPoint = _coverHeap.PopPoint();
        }
    }

    private static PowerContext BuildPowerContext(
        CoverSearchData data,
        BotGlobalsCoverSettings coverSettings,
        BotGlobalsCoreSettings core,
        Vector3 botPos,
        Vector3 centerPos,
        CoverShootType shootType,
        EnemyInfo? goalEnemy)
    {
        PowerContext ctx = default;
        ctx.BotPos = botPos;
        ctx.CenterPos = centerPos;
        ctx.CheckClosestFriend = coverSettings.CHECK_CLOSEST_FRIEND && data.CloseFriendCover.HasValue;
        ctx.CloseFriendPos = data.CloseFriendCover.GetValueOrDefault();
        ctx.CloseFriendDist = coverSettings.CHECK_CLOSEST_FRIEND_DIST;

        switch (data.SearchType)
        {
            case CoverSearchType.shoot_toCover_toBot_Distances:
                ctx.Mode = PowerMode.ShootToCoverToBot;
                break;

            case CoverSearchType.distToBotAndToCenter:
                ctx.Mode = PowerMode.DistToBotAndToCenter;
                break;

            case CoverSearchType.distToToCenter:
                ctx.Mode = PowerMode.DistToCenter;
                break;

            case CoverSearchType.closerToSelectedPoint:
                ctx.Mode = PowerMode.CloserToSelectedPoint;
                ctx.HasPointToBeClose = data.PointToBeClose.HasValue;
                ctx.PointToBeClose = data.PointToBeClose.GetValueOrDefault();
                ctx.MaxYDiffToProtect = core.MAX_Y_DIFF_TO_PROTECT;
                ctx.GoodDistToPoint = core.GOOD_DIST_TO_POINT;
                break;

            default:
            {
                Type dataType = data.GetType();
                if (dataType == typeof(CoverSearchData))
                {
                    ctx.Mode = PowerMode.DefaultBase;
                }
                else if (dataType == typeof(CoverSearchDataWithPrefDist))
                {
                    ctx.Mode = PowerMode.DefaultPrefDist;
                    ctx.PrefDist = ((CoverSearchDataWithPrefDist)data)._preferedDist;
                }
                else
                {
                    ctx.Mode = PowerMode.UnknownSubclass;
                    break;
                }

                ctx.RecentEnemy = goalEnemy != null && (Time.time - goalEnemy.TimeLastSeen < 6f);
                ctx.IsHideShootType = shootType == CoverShootType.hide;
                ctx.DependsYDistToBot = coverSettings.DEPENDS_Y_DIST_TO_BOT;
                ctx.DefenceLevelShift = core.DEFENCE_LEVEL_SHIFT;
                break;
            }
        }

        return ctx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float CalcPower(CoverSearchData data, in PowerContext ctx, GroupPoint point)
    {
        Vector3 pos = point._position;
        switch (ctx.Mode)
        {
            case PowerMode.DefaultBase:
            case PowerMode.DefaultPrefDist:
            {
                float preferedDist = (pos - ctx.BotPos).magnitude;
                if (ctx.Mode == PowerMode.DefaultPrefDist)
                {
                    preferedDist = Mathf.Abs(preferedDist - ctx.PrefDist);
                }

                float coef;
                if (ctx.RecentEnemy)
                {
                    coef = 1f / preferedDist;
                }
                else
                {
                    float defenceLevel = ctx.IsHideShootType ? point.DefenceLevel : 1f;
                    float num = defenceLevel - ctx.DefenceLevelShift;
                    if (num <= 1f)
                    {
                        num = 1f;
                    }
                    coef = num / preferedDist;
                }

                if (ctx.DependsYDistToBot && Mathf.Abs(pos.y - ctx.BotPos.y) > 1f)
                {
                    coef *= 0.1f;
                }

                float friendCoef = (ctx.CheckClosestFriend && (pos - ctx.CloseFriendPos).magnitude < ctx.CloseFriendDist)
                    ? -550f
                    : 0f;
                return coef + friendCoef;
            }

            case PowerMode.DistToBotAndToCenter:
            {
                float distToBot = (pos - ctx.BotPos).magnitude;
                float distToCenter = (pos - ctx.CenterPos).magnitude;
                float friendCoef = (ctx.CheckClosestFriend && (pos - ctx.CloseFriendPos).magnitude < ctx.CloseFriendDist)
                    ? -550f
                    : 0f;
                return 50.3f / distToCenter + 10f / distToBot + friendCoef;
            }

            case PowerMode.DistToCenter:
            {
                float sqrMag = (pos - ctx.CenterPos).sqrMagnitude;
                float friendCoef = (ctx.CheckClosestFriend && (pos - ctx.CloseFriendPos).magnitude < ctx.CloseFriendDist)
                    ? -550f
                    : 0f;
                return 1f / sqrMag + friendCoef;
            }

            case PowerMode.ShootToCoverToBot:
            {
                float distToBot = (pos - ctx.BotPos).magnitude;
                float friendCoef = (ctx.CheckClosestFriend && (pos - ctx.CloseFriendPos).magnitude < ctx.CloseFriendDist)
                    ? -550f
                    : 0f;
                return 1f / distToBot + friendCoef;
            }

            case PowerMode.CloserToSelectedPoint:
            {
                float num = 0f;
                float num2 = 0f;
                if (ctx.HasPointToBeClose)
                {
                    Vector3 v = ctx.PointToBeClose - pos;
                    if (Mathf.Abs(v.y) > ctx.MaxYDiffToProtect)
                    {
                        num2 = -55150f;
                    }
                    v.y = 0f;
                    num = v.magnitude;
                }
                return num2 + 350f / Mathf.Abs(num - ctx.GoodDistToPoint);
            }

            default:
                return data.CalcPowerOnlyDistToBot(point);
        }
    }

    private static bool IsPointGoodFast(
        CoverSearchData data,
        BotCoverSearchInfo botInfo,
        BotSettingsComponents botSettings,
        GroupPoint point,
        int botId,
        Vector3 botPos,
        bool isAssault,
        bool isMarksman,
        bool deleteBehindEnemies,
        HashSet<Vector3> carePositions,
        ECheckSHootHide checkShootHide,
        CoverShootType shootType,
        ShootToPoint? shoot2Point,
        float minSDistToCarePos,
        bool useLineCastToCover,
        bool useAngCastToCover,
        LayerMask lookSensorMask,
        EnemyInfo? goalEnemy,
        out bool canIShootToEnemy)
    {
        canIShootToEnemy = false;

        if (isAssault && point.CoverType == CoverType.Foliage)
        {
            return false;
        }

        ECoverPointSpecial reqSpecial = data.Special;
        if (reqSpecial > (ECoverPointSpecial)0 && (point.Special & reqSpecial) != reqSpecial)
        {
            return false;
        }

        int? envId = data.EnvironmentId;
        if (envId.HasValue)
        {
            if (point.IdEnvironment != envId.GetValueOrDefault())
            {
                return false;
            }
        }
        else
        {
            int? placeInfo = data.PlaceInfo;
            if (placeInfo.HasValue && point.PlaceId != placeInfo.GetValueOrDefault())
            {
                return false;
            }
        }

        if (deleteBehindEnemies && !IsPointBehindEnemyFast(botPos, carePositions, point, data))
        {
            return false;
        }

        if (point.IsSpotted)
        {
            return false;
        }

        if (!point.IsFreeById(botId))
        {
            return false;
        }

        switch (checkShootHide)
        {
            case ECheckSHootHide.shootAndHide:
                return CheckCanShotHideFast(
                    botInfo,
                    botSettings,
                    point,
                    isMarksman,
                    shootType,
                    shoot2Point,
                    carePositions,
                    minSDistToCarePos,
                    useLineCastToCover,
                    useAngCastToCover,
                    lookSensorMask,
                    goalEnemy,
                    data,
                    out canIShootToEnemy);

            case ECheckSHootHide.shoot:
                return CheckCanOnlyShootFast(
                    botInfo,
                    botSettings,
                    point,
                    shootType,
                    shoot2Point,
                    carePositions,
                    minSDistToCarePos,
                    lookSensorMask,
                    data,
                    out canIShootToEnemy);

            case ECheckSHootHide.hide:
                return CheckCanOnlyHideFast(
                    point,
                    carePositions,
                    minSDistToCarePos,
                    useLineCastToCover,
                    useAngCastToCover);

            default:
                return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPointBehindEnemyFast(
        Vector3 centerPos,
        HashSet<Vector3> carePositions,
        GroupPoint point,
        CoverSearchData searchData)
    {
        // Exact vanilla double-increment of PointsCheckedTotal inside IsPointBehindEnemy (CoverFindLibrary.cs:104).
        searchData.PointsCheckedTotal++;

        Vector3 pointPos = point._position;
        foreach (Vector3 carePosition in carePositions)
        {
            if ((centerPos - carePosition).sqrMagnitude > 0.001f)
            {
                Vector3 rhs = centerPos - carePosition;
                Vector3 lhs = pointPos - carePosition;
                lhs.y = 0f;
                rhs.y = 0f;
                if (!(Vector3.Dot(lhs, rhs) >= 0f))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool CheckCanOnlyShootFast(
        BotCoverSearchInfo botInfo,
        BotSettingsComponents botSettings,
        GroupPoint point,
        CoverShootType withShoot,
        ShootToPoint? shootToPoint,
        HashSet<Vector3> carePositions,
        float minSDistToCarePos,
        LayerMask lookSensorMask,
        CoverSearchData data,
        out bool canIShootToEnemy)
    {
        canIShootToEnemy = false;

        // Exact vanilla CoverFindLibrary.cs:14 condition (un-negated IsDangerPositionFarEnough).
        // Do NOT invert: preserves exact vanilla cover selection.
        if (IsDangerPositionFarEnoughHashSet(point._position, carePositions, minSDistToCarePos))
        {
            return false;
        }

        bool canShoot = false;
        switch (withShoot)
        {
            case CoverShootType.grenade:
                canShoot = AIGrenadeHelper.CanThrowGrenade2(
                    point.FirePosition,
                    shootToPoint!.Point,
                    botInfo.BotGrenadeController,
                    AIGreandeAng.ang45,
                    botSettings.Grenade.MIN_THROW_GRENADE_DIST_SQRT).CanThrow;
                break;

            case CoverShootType.shoot:
                canShoot = AIUtility.CanShootToTarget(shootToPoint, point.FirePosition, lookSensorMask);
                data.PointsCheckedRay++;
                break;
        }

        canIShootToEnemy = canShoot;
        return canShoot;
    }

    private static bool CheckCanShotHideFast(
        BotCoverSearchInfo botInfo,
        BotSettingsComponents botSettings,
        GroupPoint point,
        bool isMarksman,
        CoverShootType withShoot,
        ShootToPoint? shootToPoint,
        HashSet<Vector3> carePositions,
        float minSDistToCarePos,
        bool useLineCastToCover,
        bool useAngCastToCover,
        LayerMask lookSensorMask,
        EnemyInfo? goalEnemy,
        CoverSearchData data,
        out bool canIShootToEnemy)
    {
        canIShootToEnemy = false;

        if (!point.AlwaysGood)
        {
            if (!CanIHideHashSet(
                    point._position,
                    point.WallDirection,
                    carePositions,
                    minSDistToCarePos,
                    useLineCastToCover,
                    useAngCastToCover))
            {
                return false;
            }

            bool canShoot = false;
            switch (withShoot)
            {
                case CoverShootType.shoot:
                    canShoot = AIUtility.CanShootToTarget(shootToPoint, point.FirePosition, lookSensorMask);
                    data.PointsCheckedRay++;
                    break;

                case CoverShootType.grenade:
                    canShoot = AIGrenadeHelper.CanThrowGrenade2(
                        point.FirePosition,
                        shootToPoint!.Point,
                        botInfo.BotGrenadeController,
                        AIGreandeAng.ang45,
                        botSettings.Grenade.MIN_THROW_GRENADE_DIST_SQRT).CanThrow;
                    break;

                case CoverShootType.hide:
                    canIShootToEnemy = false;
                    return true;
            }

            if (canShoot)
            {
                canIShootToEnemy = true;
                return true;
            }

            return false;
        }

        if (!isMarksman && !IsDangerPositionFarEnoughHashSet(point._position, carePositions, minSDistToCarePos))
        {
            return false;
        }

        if (goalEnemy != null)
        {
            Vector3 target = goalEnemy.CurrPosition + BotOwner.STAY_HEIGHT;
            Vector3 firePosition = point.FirePosition;
            Vector3 direction = target - firePosition;
            if (Physics.Raycast(
                    new Ray(firePosition, direction),
                    out _,
                    direction.magnitude,
                    LayersMaskController.HighPolyWithTerrainMask))
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckCanOnlyHideFast(
        GroupPoint point,
        HashSet<Vector3> carePositions,
        float minSDistToCarePos,
        bool useLineCastToCover,
        bool useAngCastToCover)
    {
        if (!point.AlwaysGood)
        {
            return CanIHideHashSet(
                point._position,
                point.WallDirection,
                carePositions,
                minSDistToCarePos,
                useLineCastToCover,
                useAngCastToCover);
        }

        return IsDangerPositionFarEnoughHashSet(point._position, carePositions, minSDistToCarePos);
    }

    // =========================================================================
    // 2A-2. CoverFindGraphFunc.GetClosestPoint(...)
    // =========================================================================

    private static bool GetClosestPointPrefix(
        CoverFindGraphFunc __instance,
        BotOwner? bot,
        Vector3 pos,
        bool noRestrictions,
        Func<GroupPoint, bool>? goodFunc,
        bool printErrorLogsIfFail,
        int maxIterations,
        ref CustomNavigationPoint? __result,
        bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || !RuntimeGate.GateOptimizeBotCoverSearch
            || !RuntimeGate.IsMainThread
            || _inClosestSearch)
        {
            return true;
        }

        if (__instance == null
            || bot == null
            || bot.CoverSearchInfo == null
            || !IsBotReadyForFastCoverSearch(bot))
        {
            return true;
        }

        if (AILogger.Instance != null && AILogger.Instance.IsTraceEnable())
        {
            return true;
        }

        // Run unmodified vanilla GetStartPoint outside EngineFixes' RuntimeGate.Fail boundary
        // so any vanilla voxel/graph exception (e.g. out-of-bounds null voxelSafe) propagates
        // directly to the caller's catch block identically to vanilla.
        _ = bot.StartCorePoint.ConnectionGroupId;
        GroupPoint? initialStartPoint = CoverFindGraphFunc.GetStartPoint(bot.CoverSearchInfo, pos, out _);

        try
        {
            _inClosestSearch = true;
            try
            {
                __result = RunClosestPointFast(__instance, bot, pos, noRestrictions, goodFunc, maxIterations, initialStartPoint);
                ClosestSearchesFast++;
                return false;
            }
            finally
            {
                _inClosestSearch = false;
                _closestHeap.Clear();
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "CoverFindGraphFunc.GetClosestPoint");
            return true;
        }
    }

    private static CustomNavigationPoint? RunClosestPointFast(
        CoverFindGraphFunc finder,
        BotOwner bot,
        Vector3 pos,
        bool noRestrictions,
        Func<GroupPoint, bool>? goodFunc,
        int maxIterations,
        GroupPoint? initialStartPoint)
    {
        int botId = bot.Id;
        BotCoverSearchInfo searchInfo = bot.CoverSearchInfo;
        finder._doFullLogs = false;

        // Pass 0: caller's requested parameters.
        // Pass 1 (only if pass 0 failed and !curNoRestrictions): exact equivalent of CoverFindGraphFunc.cs:134
        // recursive call GetClosestPoint(bot, pos, noRestrictions: true, null, printErrorLogsIfFail: false, maxIterations: 1000).
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool curNoRestrictions = attempt == 0 ? noRestrictions : true;
            Func<GroupPoint, bool>? curGoodFunc = attempt == 0 ? goodFunc : null;
            int curMaxIterations = attempt == 0 ? maxIterations : BotCoverSearchMath.ClosestPointHardIterationCap;

            if (curGoodFunc == null)
            {
                curNoRestrictions = true;
            }

            GroupPoint? startPoint = attempt == 0
                ? initialStartPoint
                : CoverFindGraphFunc.GetStartPoint(searchInfo, pos, out _);
            GroupPoint? safeCover = null;
            float lastPower = float.MaxValue;
            int iteration = 0;

            if (startPoint != null)
            {
                if (startPoint.IsFreeById(botId)
                    && !startPoint.IsSpotted
                    && (curNoRestrictions || curGoodFunc!(startPoint)))
                {
                    finder._iteration = 0;
                    finder._safeCover = null;
                    finder._lastPower = float.MaxValue;
                    return startPoint.GetById(botId);
                }

                // Exact iterative equivalent of CoverFindGraphFunc.CheckPointAndAddMore(..., noRestrictions: false, ...):
                // - Uses _closestChecked ONLY (no _atCheckList), so duplicate heap entries are pushed on
                //   neighbor expansion AND on entry via TryAdd(curUsingPoint, pos).
                // - Duplicate pops from _closestHeap increment iteration just like vanilla.
                // - Stops when iteration > min(curMaxIterations, 1000).
                _closestChecked.Reset();
                _closestHeap.Clear();

                int limit = BotCoverSearchMath.GetClosestPointIterationLimit(curMaxIterations);
                GroupPoint curUsingPoint = startPoint;

                while (true)
                {
                    iteration++;
                    if (iteration > limit)
                    {
                        break;
                    }

                    int curId = curUsingPoint.Id;
                    if (_closestChecked.Contains(curId))
                    {
                        if (_closestHeap.Count > 0)
                        {
                            curUsingPoint = _closestHeap.PopPoint();
                            continue;
                        }
                        break;
                    }

                    // Vanilla line 215 calls TryAdd(curUsingPoint, pos), pushing curUsingPoint onto the list.
                    float curPower = 1f / (curUsingPoint._position - pos).sqrMagnitude;
                    _closestHeap.Push(curUsingPoint, curPower);

                    // Vanilla line 119 always passes noRestrictions: false to CheckPointAndAddMore,
                    // so IsFreeById(botId) is always required inside the search loop.
                    if (curGoodFunc == null || curGoodFunc(curUsingPoint))
                    {
                        if (curUsingPoint.IsFreeById(botId))
                        {
                            finder._iteration = iteration;
                            finder._safeCover = null;
                            finder._lastPower = lastPower;
                            return curUsingPoint.GetById(botId);
                        }
                    }

                    if (!curUsingPoint.IsSpotted && curUsingPoint.IsFreeById(botId))
                    {
                        float num = Mathf.Abs(BestSafeCoverSqrDist - (curUsingPoint._position - pos).sqrMagnitude);
                        if (num < lastPower)
                        {
                            lastPower = num;
                            safeCover = curUsingPoint;
                        }
                    }

                    _closestChecked.TryAdd(curId);

                    List<GroupPointWay> ways = curUsingPoint.NeighbourhoodsWays;
                    int wayCount = ways.Count;
                    for (int i = 0; i < wayCount; i++)
                    {
                        GroupPoint target = ways[i].Target;
                        if (!_closestChecked.Contains(target.Id))
                        {
                            float p = 1f / (target._position - pos).sqrMagnitude;
                            _closestHeap.Push(target, p);
                        }
                    }

                    if (_closestHeap.Count == 0)
                    {
                        break;
                    }

                    curUsingPoint = _closestHeap.PopPoint();
                }
            }

            finder._iteration = iteration;
            finder._safeCover = null;
            finder._lastPower = lastPower;

            if (safeCover != null)
            {
                return safeCover.GetById(botId);
            }

            if (curNoRestrictions)
            {
                return null;
            }
        }

        return null;
    }

    // =========================================================================
    // 2A-3. PointsSearchHelper zero-alloc Prefixes
    // =========================================================================

    private static bool CanIHidePrefix(
        Vector3 posToHide,
        Vector3 wallVector,
        IEnumerable<Vector3>? positionsIMustCare,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng,
        ref bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotCoverSearch || positionsIMustCare == null)
        {
            return true;
        }

        try
        {
            if (positionsIMustCare is HashSet<Vector3> set)
            {
                __result = CanIHideHashSet(posToHide, wallVector, set, minSDistToEnemy, useRaycast, useAng);
                return false;
            }

            if (positionsIMustCare is List<Vector3> list)
            {
                __result = CanIHideList(posToHide, wallVector, list, minSDistToEnemy, useRaycast, useAng);
                return false;
            }

            if (positionsIMustCare is Vector3[] arr)
            {
                __result = CanIHideArray(posToHide, wallVector, arr, minSDistToEnemy, useRaycast, useAng);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "PointsSearchHelper.CanIHide");
            return true;
        }
    }

    private static bool CanIHideFromPosPrefix(
        Vector3 posToHide,
        Vector3 wallVector,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng,
        Vector3 carePosition,
        ref bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotCoverSearch)
        {
            return true;
        }

        try
        {
            Vector3 posHideStay = posToHide + BotOwner.STAY_HEIGHT;
            Vector3 careStay = carePosition + BotOwner.STAY_HEIGHT;
            Vector3 dirEnemy = careStay - posHideStay;
            float sDistToEnemy = dirEnemy.sqrMagnitude;
            if (sDistToEnemy < minSDistToEnemy)
            {
                __result = false;
                return false;
            }

            if (useAng && !(sDistToEnemy <= 0.1f))
            {
                if (!Utils.IsAngLessNormalized(Utils.NormalizeFastSelf(dirEnemy), wallVector.normalized, LowestAngCoverCos))
                {
                    __result = false;
                    return false;
                }
            }

            __result = !useRaycast || Physics.Linecast(posHideStay, careStay, LayersMaskController.HighPolyWithTerrainMask);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "PointsSearchHelper.CanIHideFromPos");
            return true;
        }
    }

    private static bool IsDangerPositionFarEnoughPrefix(
        Vector3 positionToCheck,
        IEnumerable<Vector3>? positionsIMustCare,
        float minSDistToEnemy,
        ref bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotCoverSearch || positionsIMustCare == null)
        {
            return true;
        }

        try
        {
            if (positionsIMustCare is HashSet<Vector3> set)
            {
                __result = IsDangerPositionFarEnoughHashSet(positionToCheck, set, minSDistToEnemy);
                return false;
            }

            if (positionsIMustCare is List<Vector3> list)
            {
                for (int i = 0, n = list.Count; i < n; i++)
                {
                    if (!((list[i] - positionToCheck).sqrMagnitude >= minSDistToEnemy))
                    {
                        __result = false;
                        return false;
                    }
                }
                __result = true;
                return false;
            }

            if (positionsIMustCare is Vector3[] arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (!((arr[i] - positionToCheck).sqrMagnitude >= minSDistToEnemy))
                    {
                        __result = false;
                        return false;
                    }
                }
                __result = true;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "PointsSearchHelper.IsDangerPositionFarEnough");
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDangerPositionFarEnoughHashSet(
        Vector3 positionToCheck,
        HashSet<Vector3> positionsIMustCare,
        float minSDistToEnemy)
    {
        foreach (Vector3 item in positionsIMustCare)
        {
            if (!((item - positionToCheck).sqrMagnitude >= minSDistToEnemy))
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanIHideHashSet(
        Vector3 posToHide,
        Vector3 wallVector,
        HashSet<Vector3> positionsIMustCare,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng)
    {
        if (positionsIMustCare.Count == 0)
        {
            return true;
        }

        Vector3 posHideStay = posToHide + BotOwner.STAY_HEIGHT;
        Vector3 wallNorm = useAng ? wallVector.normalized : default;
        foreach (Vector3 item in positionsIMustCare)
        {
            if (!CanIHideFromPosInline(posHideStay, wallNorm, minSDistToEnemy, useRaycast, useAng, item))
            {
                return false;
            }
        }
        return true;
    }

    private static bool CanIHideList(
        Vector3 posToHide,
        Vector3 wallVector,
        List<Vector3> positionsIMustCare,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng)
    {
        int count = positionsIMustCare.Count;
        if (count == 0)
        {
            return true;
        }

        Vector3 posHideStay = posToHide + BotOwner.STAY_HEIGHT;
        Vector3 wallNorm = useAng ? wallVector.normalized : default;
        for (int i = 0; i < count; i++)
        {
            if (!CanIHideFromPosInline(posHideStay, wallNorm, minSDistToEnemy, useRaycast, useAng, positionsIMustCare[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool CanIHideArray(
        Vector3 posToHide,
        Vector3 wallVector,
        Vector3[] positionsIMustCare,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng)
    {
        int count = positionsIMustCare.Length;
        if (count == 0)
        {
            return true;
        }

        Vector3 posHideStay = posToHide + BotOwner.STAY_HEIGHT;
        Vector3 wallNorm = useAng ? wallVector.normalized : default;
        for (int i = 0; i < count; i++)
        {
            if (!CanIHideFromPosInline(posHideStay, wallNorm, minSDistToEnemy, useRaycast, useAng, positionsIMustCare[i]))
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanIHideFromPosInline(
        Vector3 posHideStay,
        Vector3 wallNorm,
        float minSDistToEnemy,
        bool useRaycast,
        bool useAng,
        Vector3 carePosition)
    {
        Vector3 careStay = carePosition + BotOwner.STAY_HEIGHT;
        Vector3 dirEnemy = careStay - posHideStay;
        float sDistToEnemy = dirEnemy.sqrMagnitude;
        if (sDistToEnemy < minSDistToEnemy)
        {
            return false;
        }

        if (useAng)
        {
            // Keep `!(sDistToEnemy <= 0.1f)` so NaN enters IsAngLessNormalized and returns false, matching vanilla.
            if (!(sDistToEnemy <= 0.1f)
                && !Utils.IsAngLessNormalized(Utils.NormalizeFastSelf(dirEnemy), wallNorm, LowestAngCoverCos))
            {
                return false;
            }
        }

        if (useRaycast)
        {
            return Physics.Linecast(posHideStay, careStay, LayersMaskController.HighPolyWithTerrainMask);
        }

        return true;
    }

    // =========================================================================
    // 2A-4. BotCoversData.CarePositions()
    // =========================================================================

    private static bool CarePositionsPrefix(
        BotCoversData __instance,
        ref HashSet<Vector3>? __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotCoverSearch)
        {
            return true;
        }

        if (__instance == null)
        {
            return true;
        }

        BotOwner? owner = __instance._owner;
        var core = BotInternalSettingsController.Core;
        if (owner == null
            || core == null
            || owner.BotsGroup == null
            || owner.BotsGroup.Enemies == null
            || owner.Memory == null
            || owner.Memory.GoalTarget == null
            || owner.BewareGrenade == null
            || owner.ArtilleryDangerPlace == null
            || owner.Transform == null)
        {
            return true;
        }

        try
        {
            var hashSet = new HashSet<Vector3>();
            Vector3 botPos = owner.Transform.position;
            float now = Time.time;
            float careTime = core.CARE_ENEMY_ONLY_TIME;
            float maxCareDistSqr = core.MAX_DANGER_CARE_DIST_SQRT;

            foreach (BotGroupEnemyInfo value in owner.BotsGroup.Enemies.Values)
            {
                if (value.IsHaveSeen && now - value.EnemyLastSeenTimeReal < careTime)
                {
                    Vector3 enemyPos = value.EnemyLastPosition;
                    if (!BotCoverSearchMath.ShouldFilterCarePosition(enemyPos.SqrDistance(botPos), maxCareDistSqr))
                    {
                        hashSet.Add(enemyPos);
                    }
                }
            }

            if (owner.Memory.GoalTarget.HavePlaceTarget() && owner.Memory.GoalTarget.IsDanger)
            {
                Vector3 basePoint = owner.Memory.GoalTarget.GoalTarget.BasePoint;
                if (!BotCoverSearchMath.ShouldFilterCarePosition(basePoint.SqrDistance(botPos), maxCareDistSqr))
                {
                    hashSet.Add(basePoint);
                }
            }

            var grenadeDangerPoint = owner.BewareGrenade.GrenadeDangerPoint;
            if (grenadeDangerPoint != null && grenadeDangerPoint.Grenade != null)
            {
                Vector3 dangerPoint = grenadeDangerPoint.DangerPoint;
                if (!BotCoverSearchMath.ShouldFilterCarePosition(dangerPoint.SqrDistance(botPos), maxCareDistSqr))
                {
                    hashSet.Add(dangerPoint);
                }
            }

            if (owner.ArtilleryDangerPlace.IsActive)
            {
                var artilleryZones = owner.BotsController.ArtilleryZonesController;
                foreach (KeyValuePair<string, List<CustomNavigationPoint>> activeZonesSpottedCover
                         in owner.ArtilleryDangerPlace.ActiveZonesSpottedCovers)
                {
                    if (artilleryZones.TryGetZoneById(activeZonesSpottedCover.Key, out var zoneData))
                    {
                        Vector3 zonePos = zoneData.Position;
                        if (!BotCoverSearchMath.ShouldFilterCarePosition(zonePos.SqrDistance(botPos), maxCareDistSqr))
                        {
                            hashSet.Add(zonePos);
                        }
                    }
                }
            }

            __result = hashSet;
            CarePositionsFast++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "BotCoversData.CarePositions");
            return true;
        }
    }

    // =========================================================================
    // 2A-5. CoverSearchData.RefreshCollectionInfo()
    // =========================================================================

    private static bool RefreshCollectionInfoPrefix(CoverSearchData __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || !RuntimeGate.GateOptimizeBotCoverSearch
            || !RuntimeGate.IsMainThread
            || __instance == null)
        {
            return true;
        }

        try
        {
            if (AILogger.Instance.IsTraceEnable())
            {
                return true;
            }

            // Verified in DebugCoverPointsLoggerCollector.cs: every method (StepRecursiveState,
            // LeaveRecursive, AddKeyInfo, AddGroupsAtStep, TryPrint) early-returns without mutating
            // any instance state when !AILogger.Instance.IsTraceEnable(), and the constructor does
            // not read `bot` when !IsEnable().
            DebugCoverPointsLoggerCollector? disabled = _disabledCollector;
            if (disabled == null
                || disabled._lists == null
                || disabled._lists.Count > 0
                || disabled._index != 0
                || disabled._activeSet != null
                || disabled._botInfo != null)
            {
                disabled = new DebugCoverPointsLoggerCollector(null!, default);
                _disabledCollector = disabled;
            }

            __instance.DebugCoverPointsDataCollector = disabled;
            DisabledCollectorsReused++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotCoverSearch, ex, "CoverSearchData.RefreshCollectionInfo");
            return true;
        }
    }

    // =========================================================================
    // 2B. AICoreController Dead-Bot Leak Fix
    // =========================================================================

    private static void AiCoreControllerUpdatePrefix(AICoreController __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || !RuntimeGate.GateFixAiControllerDeadBotLeak
            || __instance == null
            || !__instance._enable)
        {
            return;
        }

        HashSet<AICoreAgentBase>? listToDel = __instance._listToDel;
        if (listToDel == null || listToDel.Count == 0)
        {
            return;
        }

        try
        {
            HashSet<AICoreAgentBase>? listAgents = __instance._listAgents;
            if (listAgents != null)
            {
                foreach (AICoreAgentBase item in listToDel)
                {
                    listAgents.Remove(item);
                }
            }

            DeadBotAgentsReclaimed += listToDel.Count;
            listToDel.Clear();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAiControllerDeadBotLeak, ex, "AICoreController.Update");
        }
    }

    private static void AiCoreControllerClearPostfix(AICoreController __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !_initialized
            || !RuntimeGate.GateFixAiControllerDeadBotLeak
            || __instance == null)
        {
            return;
        }

        try
        {
            __instance._listToDel?.Clear();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAiControllerDeadBotLeak, ex, "AICoreController.Clear");
        }
    }
}
