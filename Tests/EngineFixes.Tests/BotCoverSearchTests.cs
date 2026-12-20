using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

internal static class BotCoverSearchTests
{
    public static void Run()
    {
        TestCoverMaxHeapUnitAndNaNParity();
        TestGenerationVisitedSet();
        TestMathHelpers();
        TestCoverSearchDifferentialFuzz10000Seeds();
        TestClosestPointDifferentialFuzz2000Seeds();
        TestLiveAssemblyCSharpMetadata();
        TestBotCoverSearchSourceInvariants();
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond)
        {
            throw new InvalidOperationException("ASSERT FAILED: " + message);
        }
    }

    // =========================================================================
    // Exact vanilla reference priority list (NetCalcSortedList + GroupPointSearchData)
    // =========================================================================

    private sealed class RefEntry<T> : IComparable<RefEntry<T>>
    {
        public readonly T Point;
        public readonly float Power;

        public RefEntry(T point, float power)
        {
            Point = point;
            Power = power;
        }

        public int CompareTo(RefEntry<T>? other)
        {
            if (other == null) return -1;
            if (Power > other.Power) return -1;
            if (Power < other.Power) return 1;
            return 0;
        }
    }

    private sealed class RefNetCalcSortedList<T>
    {
        private readonly List<RefEntry<T>> _list = new();

        public int Count => _list.Count;

        public void Clear() => _list.Clear();

        public void Add(RefEntry<T> e)
        {
            int idx = 0;
            while (idx < _list.Count)
            {
                if (e.CompareTo(_list[idx]) == -1)
                {
                    _list.Insert(idx, e);
                    return;
                }
                idx++;
            }
            _list.Add(e);
        }

        public RefEntry<T> TakeFirstAndRemove()
        {
            RefEntry<T> first = _list[0];
            _list.Remove(first);
            return first;
        }
    }

    // =========================================================================
    // 1. CoverMaxHeap unit tests, NaN/Inf/tie parity, and reference release
    // =========================================================================

    private static void TestCoverMaxHeapUnitAndNaNParity()
    {
        // FIFO tie-breaking across finite, +Inf, -Inf, -0f/+0f
        var heap = new CoverMaxHeap<int>(8);
        heap.Push(1, 5f);
        heap.Push(2, float.PositiveInfinity);
        heap.Push(3, 5f);
        heap.Push(4, float.PositiveInfinity);
        heap.Push(5, -0f);
        heap.Push(6, +0f);
        heap.Push(7, float.NegativeInfinity);
        heap.Push(8, float.NegativeInfinity);
        heap.Push(9, 5f);

        int[] expected = { 2, 4, 1, 3, 9, 5, 6, 7, 8 };
        for (int i = 0; i < expected.Length; i++)
        {
            Assert(!heap.IsNaNFallbackActive, "non-NaN sequence must stay on binary heap fast path");
            int got = heap.PopPoint();
            Assert(got == expected[i], $"FIFO tie order mismatch at index {i}: expected {expected[i]}, got {got}");
        }
        Assert(heap.Count == 0, "heap empty after pops");

        // Growth beyond default 512 capacity
        var bigHeap = new CoverMaxHeap<int>(CoverMaxHeap<int>.DefaultInitialCapacity);
        for (int i = 0; i < 1500; i++)
        {
            bigHeap.Push(i, i % 17);
        }
        Assert(bigHeap.Capacity >= 1500 && bigHeap.Count == 1500, "heap grew cleanly past 512");
        float prevPower = float.PositiveInfinity;
        int prevOrder = -1;
        while (bigHeap.Count > 0)
        {
            CoverHeapEntry<int> e = bigHeap.Pop();
            Assert(e.Power < prevPower || (e.Power == prevPower && e.Order > prevOrder),
                $"heap order violation: prev=({prevPower},{prevOrder}) cur=({e.Power},{e.Order})");
            prevPower = e.Power;
            prevOrder = e.Order;
        }

        // 1,000 randomized push/pop sequences mixing finite, duplicates, +Inf, -Inf, -0/+0, AND NaN
        var rng = new Random(0x50FE1234);
        var refList = new RefNetCalcSortedList<int>();
        var testHeap = new CoverMaxHeap<int>(16);

        for (int trial = 0; trial < 1000; trial++)
        {
            refList.Clear();
            testHeap.Clear();
            Assert(!testHeap.IsNaNFallbackActive, "Clear must reset NaN fallback");

            int ops = 10 + rng.Next(80);
            int nextId = 0;
            for (int op = 0; op < ops; op++)
            {
                bool doPush = refList.Count == 0 || rng.Next(100) < 65;
                if (doPush)
                {
                    int id = nextId++;
                    int kind = rng.Next(10);
                    float power = kind switch
                    {
                        0 => float.NaN,
                        1 => float.PositiveInfinity,
                        2 => float.NegativeInfinity,
                        3 => -0f,
                        4 => 0f,
                        5 or 6 => rng.Next(-3, 4), // frequent exact ties
                        _ => (float)(rng.NextDouble() * 200.0 - 100.0),
                    };

                    refList.Add(new RefEntry<int>(id, power));
                    testHeap.Push(id, power);
                }
                else
                {
                    RefEntry<int> exp = refList.TakeFirstAndRemove();
                    CoverHeapEntry<int> got = testHeap.Pop();
                    Assert(exp.Point == got.Point,
                        $"heap vs NetCalcSortedList mismatch on trial {trial} op {op}: expected id={exp.Point}({exp.Power}), got id={got.Point}({got.Power})");
                }
                Assert(refList.Count == testHeap.Count, $"count mismatch on trial {trial} op {op}");
            }

            while (refList.Count > 0)
            {
                RefEntry<int> exp = refList.TakeFirstAndRemove();
                CoverHeapEntry<int> got = testHeap.Pop();
                Assert(exp.Point == got.Point,
                    $"drain mismatch on trial {trial}: expected id={exp.Point}({exp.Power}), got id={got.Point}({got.Power})");
            }
        }

        // Reference clearing on Clear() and ClearAndRelease()
        var refHeap = new CoverMaxHeap<object>(16);
        WeakReference wrClear = PushAndClearForGcTest(refHeap, releaseArray: false);
        ForceFullGc();
        Assert(!wrClear.IsAlive, "CoverMaxHeap.Clear() must zero object references so GC collects them");

        WeakReference wrRelease = PushAndClearForGcTest(refHeap, releaseArray: true);
        ForceFullGc();
        Assert(!wrRelease.IsAlive, "CoverMaxHeap.ClearAndRelease() must drop object references");
        Assert(refHeap.Capacity == 0 && refHeap.Count == 0, "ClearAndRelease drops backing array");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PushAndClearForGcTest(CoverMaxHeap<object> heap, bool releaseArray)
    {
        object payload = new byte[64];
        var wr = new WeakReference(payload);
        heap.Push(payload, 10f);
        heap.Push(new byte[32], 5f);
        _ = heap.PopPoint();
        if (releaseArray)
        {
            heap.ClearAndRelease();
        }
        else
        {
            heap.Clear();
        }
        return wr;
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    // =========================================================================
    // 2. GenerationVisitedSet unit tests (growth, overflow, int.MaxValue wraparound)
    // =========================================================================

    private static void TestGenerationVisitedSet()
    {
        var set = new GenerationVisitedSet(initialCapacity: 16);
        Assert(set.StampsLength == 0 && !set.HasOverflow, "starts lazily unallocated");
        Assert(!set.Contains(0) && !set.Contains(-1) && !set.Contains(500000), "empty set contains nothing");

        // Normal adds & duplicates
        Assert(set.TryAdd(0), "add 0");
        Assert(!set.TryAdd(0), "duplicate 0 rejected");
        Assert(set.Contains(0), "contains 0");
        Assert(set.StampsLength == 16 && !set.HasOverflow, "allocated initial 16 with no overflow");

        // Mid-generation resize preserves existing stamps
        Assert(set.TryAdd(100), "add 100 triggers growth");
        Assert(set.StampsLength >= 128 && !set.HasOverflow, "grew array without overflow");
        Assert(set.Contains(0) && set.Contains(100) && !set.Contains(99), "resize preserved existing stamps");

        // Grow up to MaxArrayCap - 1
        int maxInRange = GenerationVisitedSet.MaxArrayCap - 1;
        Assert(set.TryAdd(maxInRange), "add MaxArrayCap - 1");
        Assert(set.StampsLength == GenerationVisitedSet.MaxArrayCap && !set.HasOverflow, "capped at MaxArrayCap without overflow");
        Assert(set.Contains(0) && set.Contains(100) && set.Contains(maxInRange), "all in-range entries present");

        // Reset clears in O(1)
        int genBefore = set.CurrentGeneration;
        set.Reset();
        Assert(set.CurrentGeneration == genBefore + 1, "generation incremented");
        Assert(!set.Contains(0) && !set.Contains(100) && !set.Contains(maxInRange), "reset cleared all entries");

        // Overflow IDs (negative and >= MaxArrayCap)
        int[] overflowIds = { -1, -12345, int.MinValue, GenerationVisitedSet.MaxArrayCap, GenerationVisitedSet.MaxArrayCap + 7, int.MaxValue };
        foreach (int oid in overflowIds)
        {
            Assert(!set.Contains(oid), $"overflow {oid} initially absent");
            Assert(set.TryAdd(oid), $"overflow {oid} first TryAdd true");
            Assert(!set.TryAdd(oid), $"overflow {oid} duplicate TryAdd false");
            Assert(set.Contains(oid), $"overflow {oid} present");
        }
        Assert(set.HasOverflow, "overflow HashSet allocated lazily");

        set.Reset();
        foreach (int oid in overflowIds)
        {
            Assert(!set.Contains(oid), $"overflow {oid} cleared by Reset");
        }

        // int.MaxValue generation wraparound safety (must clear stale gen-1 AND gen-MaxValue stamps!)
        var wrapSet = new GenerationVisitedSet(initialCapacity: 64);
        Assert(wrapSet.CurrentGeneration == 1, "initial gen is 1");
        Assert(wrapSet.TryAdd(7), "add 7 at gen=1");
        wrapSet.ForceGenerationForTest(int.MaxValue);
        Assert(!wrapSet.Contains(7), "7 from gen=1 not visible at gen=int.MaxValue");
        Assert(wrapSet.TryAdd(42), "add 42 at gen=int.MaxValue");
        Assert(wrapSet.Contains(42), "42 present at gen=int.MaxValue");
        Assert(wrapSet.TryAdd(-5), "add overflow -5 at gen=int.MaxValue");

        wrapSet.Reset();
        Assert(wrapSet.CurrentGeneration == 1, "generation wrapped to 1");
        Assert(!wrapSet.Contains(7), "stale gen=1 entry MUST be cleared on wraparound");
        Assert(!wrapSet.Contains(42), "gen=int.MaxValue entry MUST be cleared on wraparound");
        Assert(!wrapSet.Contains(-5), "overflow entry MUST be cleared on wraparound");
        Assert(wrapSet.TryAdd(7) && wrapSet.TryAdd(42), "re-adding after wraparound succeeds");

        wrapSet.Release();
        Assert(wrapSet.StampsLength == 0 && !wrapSet.HasOverflow && wrapSet.CurrentGeneration == 1,
            "Release drops array and overflow");
    }

    // =========================================================================
    // 3. Pure math helpers
    // =========================================================================

    private static void TestMathHelpers()
    {
        for (int pt = 0; pt <= 7; pt++)
        {
            for (int req = 0; req <= 7; req++)
            {
                bool expected = req <= 0 || (pt & req) == req;
                Assert(BotCoverSearchMath.HasSpecialFlags(pt, req) == expected, $"HasSpecialFlags({pt},{req})");
            }
        }

        Assert(!BotCoverSearchMath.ShouldDropExtraPlacements(false, 50, 50), "count == step does not drop");
        Assert(BotCoverSearchMath.ShouldDropExtraPlacements(false, 51, 50), "count > step drops");
        Assert(!BotCoverSearchMath.ShouldDropExtraPlacements(true, 100, 50), "already dropped stays false");
        Assert(!BotCoverSearchMath.ShouldDropExtraPlacements(false, 100, 0), "step == 0 never drops");
        Assert(!BotCoverSearchMath.ShouldDropExtraPlacements(false, 100, -5), "step < 0 never drops");

        Assert(BotCoverSearchMath.IsWithinCoverCheckBudgets(500, 500, 20, 20), "exact ceiling passes");
        Assert(!BotCoverSearchMath.IsWithinCoverCheckBudgets(501, 500, 20, 20), "total exceeded fails");
        Assert(!BotCoverSearchMath.IsWithinCoverCheckBudgets(500, 500, 21, 20), "ray exceeded fails");

        Assert(BotCoverSearchMath.GetClosestPointIterationLimit(250) == 250, "below 1000 kept");
        Assert(BotCoverSearchMath.GetClosestPointIterationLimit(1000) == 1000, "1000 kept");
        Assert(BotCoverSearchMath.GetClosestPointIterationLimit(5000) == 1000, "above 1000 capped");
        Assert(BotCoverSearchMath.GetClosestPointIterationLimit(0) == 0, "0 kept");

        Assert(!BotCoverSearchMath.ShouldFilterCarePosition(99f, 100f), "below max kept");
        Assert(!BotCoverSearchMath.ShouldFilterCarePosition(100f, 100f), "equal max kept");
        Assert(BotCoverSearchMath.ShouldFilterCarePosition(100.01f, 100f), "above max filtered");
        Assert(!BotCoverSearchMath.ShouldFilterCarePosition(float.NaN, 100f), "NaN kept matching vanilla RemoveWhere");
    }

    // =========================================================================
    // 4. 10,000-seed differential fuzz test for CoverFindGraphSearchData.GetCover
    // =========================================================================

    private struct Vec3
    {
        public float X, Y, Z;

        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
        public float Magnitude => MathF.Sqrt(X * X + Y * Y + Z * Z);
        public static float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    }

    private sealed class SimNode
    {
        public int Id;
        public Vec3 Pos;
        public bool IsFoliage;
        public int Special;
        public int IdEnvironment;
        public int PlaceId;
        public bool IsSpotted;
        public bool IsFree;
        public bool AlwaysGood;
        public float DefenceLevel;
        public bool CanHideResult;
        public bool CanShootRayResult;
        public bool CanThrowGrenadeResult;
        public bool AlwaysGoodRayClear;
        public readonly List<SimNode> Neighbors = new();
    }

    private sealed class SimSearchConfig
    {
        public int SearchType;       // 0..4 (CoverSearchType)
        public bool IsPrefDist;
        public float PrefDist;
        public int ShootType;        // 0=shoot, 1=hide, 2=grenade
        public int CheckShootHide;   // 0=shootAndHide, 1=shoot, 2=hide, 3=other
        public bool IsAssault;
        public bool IsMarksman;
        public bool DeleteBehindEnemies;
        public bool DependsYDistToBot;
        public bool RecentEnemy;
        public bool HasGoalEnemy;
        public float DefenceLevelShift;
        public bool CheckClosestFriend;
        public Vec3 CloseFriendPos;
        public float CloseFriendDist;
        public bool HasPointToBeClose;
        public Vec3 PointToBeClose;
        public float MaxYDiffToProtect;
        public float GoodDistToPoint;
        public Vec3 BotPos;
        public Vec3 CenterPos;
        public List<Vec3> CarePositions = new();
        public float MinSDistToCarePos;
        public int InitialSpecial;
        public int? InitialEnvId;
        public int? InitialPlaceInfo;
        public int StepToDropExtraPlacements;
        public int MaxPointsTotal;
        public int MaxPointsRay;
        public int InitialPointsTotal;
        public int InitialPointsRay;
    }

    private sealed class SimSearchState
    {
        public int Special;
        public int? EnvId;
        public int? PlaceInfo;
        public bool ExtraPlacementsDropped;
        public int PointsCheckedTotal;
        public int PointsCheckedRay;
    }

    private sealed class SimSearchResult
    {
        public int WinnerId = -1;
        public bool CanIShootToEnemy;
        public int PointsCheckedTotal;
        public int PointsCheckedRay;
        public bool ExtraPlacementsDropped;
        public int Special;
        public int? EnvId;
        public int? PlaceInfo;
        public readonly List<int> VisitedOrder = new();
    }

    private static float SimCalcPower(SimSearchConfig cfg, SimNode pt)
    {
        float friendCoef = (cfg.CheckClosestFriend && (pt.Pos - cfg.CloseFriendPos).Magnitude < cfg.CloseFriendDist)
            ? -550f
            : 0f;

        switch (cfg.SearchType)
        {
            case 0: // shoot_toCover_toBot_Distances
                return 1f / (pt.Pos - cfg.BotPos).Magnitude + friendCoef;

            case 2: // distToBotAndToCenter
            {
                float dBot = (pt.Pos - cfg.BotPos).Magnitude;
                float dCenter = (pt.Pos - cfg.CenterPos).Magnitude;
                return 50.3f / dCenter + 10f / dBot + friendCoef;
            }

            case 3: // distToToCenter
                return 1f / (pt.Pos - cfg.CenterPos).SqrMagnitude + friendCoef;

            case 4: // closerToSelectedPoint
            {
                float num = 0f;
                float num2 = 0f;
                if (cfg.HasPointToBeClose)
                {
                    Vec3 v = cfg.PointToBeClose - pt.Pos;
                    if (MathF.Abs(v.Y) > cfg.MaxYDiffToProtect) num2 = -55150f;
                    v.Y = 0f;
                    num = v.Magnitude;
                }
                return num2 + 350f / MathF.Abs(num - cfg.GoodDistToPoint);
            }

            default: // distToBot (+ CoverSearchDataWithPrefDist)
            {
                float prefDist = (pt.Pos - cfg.BotPos).Magnitude;
                if (cfg.IsPrefDist)
                {
                    prefDist = MathF.Abs(prefDist - cfg.PrefDist);
                }

                float coef;
                if (cfg.RecentEnemy)
                {
                    coef = 1f / prefDist;
                }
                else
                {
                    float defenceLevel = cfg.ShootType == 1 ? pt.DefenceLevel : 1f;
                    float num = defenceLevel - cfg.DefenceLevelShift;
                    if (num <= 1f) num = 1f;
                    coef = num / prefDist;
                }

                if (cfg.DependsYDistToBot && MathF.Abs(pt.Pos.Y - cfg.BotPos.Y) > 1f)
                {
                    coef *= 0.1f;
                }
                return coef + friendCoef;
            }
        }
    }

    private static bool SimIsDangerFarEnough(Vec3 pos, List<Vec3> carePositions, float minSDist)
    {
        for (int i = 0; i < carePositions.Count; i++)
        {
            if (!((carePositions[i] - pos).SqrMagnitude >= minSDist))
            {
                return false;
            }
        }
        return true;
    }

    private static bool SimIsPointBehindEnemy(Vec3 botPos, List<Vec3> carePositions, SimNode pt, SimSearchState state)
    {
        state.PointsCheckedTotal++;
        for (int i = 0; i < carePositions.Count; i++)
        {
            Vec3 care = carePositions[i];
            if ((botPos - care).SqrMagnitude > 0.001f)
            {
                Vec3 rhs = botPos - care;
                Vec3 lhs = pt.Pos - care;
                lhs.Y = 0f;
                rhs.Y = 0f;
                if (!(Vec3.Dot(lhs, rhs) >= 0f))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool SimIsPointGood(SimSearchConfig cfg, SimSearchState state, SimNode pt, out bool canIShootToEnemy)
    {
        canIShootToEnemy = false;

        if (cfg.IsAssault && pt.IsFoliage) return false;
        if (!BotCoverSearchMath.HasSpecialFlags(pt.Special, state.Special)) return false;

        if (state.EnvId.HasValue)
        {
            if (pt.IdEnvironment != state.EnvId.Value) return false;
        }
        else if (state.PlaceInfo.HasValue && pt.PlaceId != state.PlaceInfo.Value)
        {
            return false;
        }

        if (cfg.DeleteBehindEnemies && !SimIsPointBehindEnemy(cfg.BotPos, cfg.CarePositions, pt, state))
        {
            return false;
        }

        if (pt.IsSpotted) return false;
        if (!pt.IsFree) return false;

        switch (cfg.CheckShootHide)
        {
            case 0: // shootAndHide
                if (!pt.AlwaysGood)
                {
                    if (!pt.CanHideResult) return false;
                    bool flag2 = false;
                    switch (cfg.ShootType)
                    {
                        case 0: // shoot
                            flag2 = pt.CanShootRayResult;
                            state.PointsCheckedRay++;
                            break;
                        case 2: // grenade
                            flag2 = pt.CanThrowGrenadeResult;
                            break;
                        case 1: // hide
                            canIShootToEnemy = false;
                            return true;
                    }
                    if (flag2)
                    {
                        canIShootToEnemy = true;
                        return true;
                    }
                    return false;
                }
                if (!cfg.IsMarksman && !SimIsDangerFarEnough(pt.Pos, cfg.CarePositions, cfg.MinSDistToCarePos))
                {
                    return false;
                }
                if (cfg.HasGoalEnemy && !pt.AlwaysGoodRayClear)
                {
                    return false;
                }
                return true;

            case 1: // shoot (exact vanilla un-negated IsDangerPositionFarEnough)
                if (SimIsDangerFarEnough(pt.Pos, cfg.CarePositions, cfg.MinSDistToCarePos))
                {
                    return false;
                }
                bool flag = false;
                if (cfg.ShootType == 2) flag = pt.CanThrowGrenadeResult;
                else if (cfg.ShootType == 0)
                {
                    flag = pt.CanShootRayResult;
                    state.PointsCheckedRay++;
                }
                canIShootToEnemy = flag;
                return flag;

            case 2: // hide
                if (!pt.AlwaysGood) return pt.CanHideResult;
                return SimIsDangerFarEnough(pt.Pos, cfg.CarePositions, cfg.MinSDistToCarePos);

            default:
                return true;
        }
    }

    private static void SimTryDropExtra(SimSearchConfig cfg, SimSearchState state, int count)
    {
        if (BotCoverSearchMath.ShouldDropExtraPlacements(state.ExtraPlacementsDropped, count, cfg.StepToDropExtraPlacements))
        {
            state.EnvId = null;
            state.PlaceInfo = null;
            state.Special = 0;
            state.ExtraPlacementsDropped = true;
        }
    }

    // Exact vanilla recursive CoverFindGraphSearchData
    private static SimSearchResult RunVanillaCoverSearch(SimSearchConfig cfg, SimNode startPoint)
    {
        var atCheckList = new HashSet<int>();
        var checkedSet = new HashSet<int>();
        var list = new RefNetCalcSortedList<SimNode>();
        var state = new SimSearchState
        {
            Special = cfg.InitialSpecial,
            EnvId = cfg.InitialEnvId,
            PlaceInfo = cfg.InitialPlaceInfo,
            PointsCheckedTotal = cfg.InitialPointsTotal,
            PointsCheckedRay = cfg.InitialPointsRay,
        };
        var res = new SimSearchResult();

        RefEntry<SimNode>? TryAdd(SimNode e)
        {
            if (!checkedSet.Contains(e.Id) && !atCheckList.Contains(e.Id))
            {
                var entry = new RefEntry<SimNode>(e, SimCalcPower(cfg, e));
                atCheckList.Add(e.Id);
                list.Add(entry);
                return entry;
            }
            return null;
        }

        bool CheckPointAndAddMore(RefEntry<SimNode>? pointToCheck)
        {
            state.PointsCheckedTotal++;
            if (state.PointsCheckedTotal <= cfg.MaxPointsTotal && state.PointsCheckedRay <= cfg.MaxPointsRay)
            {
                if (pointToCheck == null) return false;
                res.VisitedOrder.Add(pointToCheck.Point.Id);
                bool isGood = SimIsPointGood(cfg, state, pointToCheck.Point, out bool canShoot);
                SimTryDropExtra(cfg, state, list.Count);
                if (isGood)
                {
                    res.WinnerId = pointToCheck.Point.Id;
                    res.CanIShootToEnemy = canShoot;
                    return true;
                }
                for (int i = 0; i < pointToCheck.Point.Neighbors.Count; i++)
                {
                    TryAdd(pointToCheck.Point.Neighbors[i]);
                }
                if (list.Count == 0) return false;
                RefEntry<SimNode> next = list.TakeFirstAndRemove();
                checkedSet.Add(next.Point.Id);
                return CheckPointAndAddMore(next);
            }
            return false;
        }

        RefEntry<SimNode>? startEntry = TryAdd(startPoint);
        CheckPointAndAddMore(startEntry);

        res.PointsCheckedTotal = state.PointsCheckedTotal;
        res.PointsCheckedRay = state.PointsCheckedRay;
        res.ExtraPlacementsDropped = state.ExtraPlacementsDropped;
        res.Special = state.Special;
        res.EnvId = state.EnvId;
        res.PlaceInfo = state.PlaceInfo;
        return res;
    }

    // Fast iterative CoverMaxHeap + GenerationVisitedSet algorithm
    private static SimSearchResult RunFastCoverSearch(
        SimSearchConfig cfg,
        SimNode startPoint,
        CoverMaxHeap<SimNode> heap,
        GenerationVisitedSet seen)
    {
        var state = new SimSearchState
        {
            Special = cfg.InitialSpecial,
            EnvId = cfg.InitialEnvId,
            PlaceInfo = cfg.InitialPlaceInfo,
            PointsCheckedTotal = cfg.InitialPointsTotal,
            PointsCheckedRay = cfg.InitialPointsRay,
        };
        var res = new SimSearchResult();

        seen.Reset();
        heap.Clear();
        seen.TryAdd(startPoint.Id);
        heap.Push(startPoint, SimCalcPower(cfg, startPoint));

        SimNode curPoint = startPoint;
        while (true)
        {
            state.PointsCheckedTotal++;
            if (!BotCoverSearchMath.IsWithinCoverCheckBudgets(
                    state.PointsCheckedTotal,
                    cfg.MaxPointsTotal,
                    state.PointsCheckedRay,
                    cfg.MaxPointsRay))
            {
                break;
            }

            res.VisitedOrder.Add(curPoint.Id);
            bool isGood = SimIsPointGood(cfg, state, curPoint, out bool canShoot);
            SimTryDropExtra(cfg, state, heap.Count);

            if (isGood)
            {
                res.WinnerId = curPoint.Id;
                res.CanIShootToEnemy = canShoot;
                break;
            }

            List<SimNode> neighbors = curPoint.Neighbors;
            for (int i = 0; i < neighbors.Count; i++)
            {
                SimNode target = neighbors[i];
                if (seen.TryAdd(target.Id))
                {
                    heap.Push(target, SimCalcPower(cfg, target));
                }
            }

            if (heap.Count == 0)
            {
                break;
            }

            curPoint = heap.PopPoint();
        }

        heap.Clear();
        res.PointsCheckedTotal = state.PointsCheckedTotal;
        res.PointsCheckedRay = state.PointsCheckedRay;
        res.ExtraPlacementsDropped = state.ExtraPlacementsDropped;
        res.Special = state.Special;
        res.EnvId = state.EnvId;
        res.PlaceInfo = state.PlaceInfo;
        return res;
    }

    private static SimNode[] BuildRandomGraph(Random rng, int seed, bool allowNaNPositions, out int startIdx)
    {
        int nodeCount = seed % 50 == 0 ? 1 : (2 + rng.Next(80));
        var nodes = new SimNode[nodeCount];

        // Mix contiguous IDs, high sparse IDs, negative IDs, and >= MaxArrayCap overflow IDs
        int idMode = seed % 7;
        var usedIds = new HashSet<int>();
        for (int i = 0; i < nodeCount; i++)
        {
            int id;
            do
            {
                id = idMode switch
                {
                    5 => rng.Next(0, GenerationVisitedSet.MaxArrayCap),
                    6 => rng.Next(3) switch
                    {
                        0 => -1 - rng.Next(10000),
                        1 => GenerationVisitedSet.MaxArrayCap + rng.Next(10000),
                        _ => rng.Next(0, 2000),
                    },
                    _ => i,
                };
            } while (!usedIds.Add(id));

            // Intentionally inject shared coordinates (equal powers) and NaN coordinates on some seeds
            float x, y, z;
            if (allowNaNPositions && rng.Next(100) < 6)
            {
                x = float.NaN;
                y = 0f;
                z = 0f;
            }
            else if (rng.Next(100) < 25)
            {
                // Quantized grid -> frequent exact power ties & zero distances (+Infinity)
                x = rng.Next(-4, 5) * 5f;
                y = rng.Next(-1, 3) * 2f;
                z = rng.Next(-4, 5) * 5f;
            }
            else
            {
                x = (float)(rng.NextDouble() * 100.0 - 50.0);
                y = (float)(rng.NextDouble() * 8.0 - 4.0);
                z = (float)(rng.NextDouble() * 100.0 - 50.0);
            }

            nodes[i] = new SimNode
            {
                Id = id,
                Pos = new Vec3(x, y, z),
                IsFoliage = rng.Next(100) < 25,
                Special = rng.Next(8),
                IdEnvironment = rng.Next(4),
                PlaceId = rng.Next(4),
                IsSpotted = rng.Next(100) < 20,
                IsFree = rng.Next(100) < 65,
                AlwaysGood = rng.Next(100) < 15,
                DefenceLevel = (float)(rng.NextDouble() * 20.0),
                CanHideResult = rng.Next(100) < 35,
                CanShootRayResult = rng.Next(100) < 30,
                CanThrowGrenadeResult = rng.Next(100) < 30,
                AlwaysGoodRayClear = rng.Next(100) < 40,
            };
        }

        // Add random edges including cycles, self-loops, and duplicate edges
        for (int i = 0; i < nodeCount; i++)
        {
            int degree = rng.Next(0, Math.Min(nodeCount, 7) + 1);
            for (int e = 0; e < degree; e++)
            {
                int target = rng.Next(nodeCount);
                nodes[i].Neighbors.Add(nodes[target]);
            }
        }

        startIdx = rng.Next(nodeCount);
        return nodes;
    }

    private static void TestCoverSearchDifferentialFuzz10000Seeds()
    {
        var sharedHeap = new CoverMaxHeap<SimNode>(16);
        var sharedSeen = new GenerationVisitedSet(64);
        int foundCount = 0;
        int startPointSecondCheckWins = 0;
        int nanSeedsTested = 0;

        for (int seed = 0; seed < 10000; seed++)
        {
            var rng = new Random(seed * 7919 + 17);
            bool injectNaN = seed % 13 == 0;
            if (injectNaN) nanSeedsTested++;

            SimNode[] nodes = BuildRandomGraph(rng, seed, allowNaNPositions: injectNaN, out int startIdx);
            SimNode startNode = nodes[startIdx];

            // Frequently place BotPos/CenterPos directly on a node position to trigger +Infinity ties
            Vec3 botPos = rng.Next(4) == 0 ? nodes[rng.Next(nodes.Length)].Pos : new Vec3(rng.Next(-20, 21), 0f, rng.Next(-20, 21));
            Vec3 centerPos = rng.Next(4) == 0 ? nodes[rng.Next(nodes.Length)].Pos : new Vec3(rng.Next(-20, 21), 0f, rng.Next(-20, 21));

            var cfg = new SimSearchConfig
            {
                SearchType = rng.Next(5),
                IsPrefDist = rng.Next(2) == 0,
                PrefDist = (float)(rng.NextDouble() * 30.0),
                ShootType = rng.Next(3),
                CheckShootHide = rng.Next(4),
                IsAssault = rng.Next(2) == 0,
                IsMarksman = rng.Next(4) == 0,
                DeleteBehindEnemies = rng.Next(2) == 0,
                DependsYDistToBot = rng.Next(2) == 0,
                RecentEnemy = rng.Next(2) == 0,
                HasGoalEnemy = rng.Next(2) == 0,
                DefenceLevelShift = (float)(rng.NextDouble() * 5.0),
                CheckClosestFriend = rng.Next(2) == 0,
                CloseFriendPos = new Vec3(rng.Next(-15, 16), 0f, rng.Next(-15, 16)),
                CloseFriendDist = 5f + rng.Next(15),
                HasPointToBeClose = rng.Next(2) == 0,
                PointToBeClose = new Vec3(rng.Next(-20, 21), 0f, rng.Next(-20, 21)),
                MaxYDiffToProtect = 2f,
                GoodDistToPoint = 10f,
                BotPos = botPos,
                CenterPos = centerPos,
                MinSDistToCarePos = (float)(rng.NextDouble() * 400.0),
                InitialSpecial = rng.Next(3) == 0 ? rng.Next(1, 8) : 0,
                InitialEnvId = rng.Next(3) == 0 ? rng.Next(4) : null,
                InitialPlaceInfo = rng.Next(3) == 0 ? rng.Next(4) : null,
                StepToDropExtraPlacements = rng.Next(6) switch
                {
                    0 => 0,
                    1 => 1,
                    2 => 2,
                    3 => 5,
                    4 => 15,
                    _ => 50,
                },
                MaxPointsTotal = rng.Next(5) == 0 ? (1 + rng.Next(25)) : 500,
                MaxPointsRay = rng.Next(4) == 0 ? rng.Next(0, 8) : 30,
                InitialPointsTotal = rng.Next(10) == 0 ? rng.Next(0, 5) : 0,
                InitialPointsRay = rng.Next(10) == 0 ? rng.Next(0, 3) : 0,
            };

            int careCount = rng.Next(0, 5);
            for (int c = 0; c < careCount; c++)
            {
                cfg.CarePositions.Add(new Vec3(rng.Next(-30, 31), 0f, rng.Next(-30, 31)));
            }

            SimSearchResult vanilla = RunVanillaCoverSearch(cfg, startNode);
            SimSearchResult fast = RunFastCoverSearch(cfg, startNode, sharedHeap, sharedSeen);

            Assert(vanilla.WinnerId == fast.WinnerId,
                $"seed {seed}: WinnerId mismatch vanilla={vanilla.WinnerId} fast={fast.WinnerId}");
            Assert(vanilla.CanIShootToEnemy == fast.CanIShootToEnemy,
                $"seed {seed}: CanIShootToEnemy mismatch vanilla={vanilla.CanIShootToEnemy} fast={fast.CanIShootToEnemy}");
            Assert(vanilla.PointsCheckedTotal == fast.PointsCheckedTotal,
                $"seed {seed}: PointsCheckedTotal mismatch vanilla={vanilla.PointsCheckedTotal} fast={fast.PointsCheckedTotal}");
            Assert(vanilla.PointsCheckedRay == fast.PointsCheckedRay,
                $"seed {seed}: PointsCheckedRay mismatch vanilla={vanilla.PointsCheckedRay} fast={fast.PointsCheckedRay}");
            Assert(vanilla.ExtraPlacementsDropped == fast.ExtraPlacementsDropped
                && vanilla.Special == fast.Special
                && vanilla.EnvId == fast.EnvId
                && vanilla.PlaceInfo == fast.PlaceInfo,
                $"seed {seed}: TryDropExtraPlacements state mismatch");
            Assert(vanilla.VisitedOrder.Count == fast.VisitedOrder.Count,
                $"seed {seed}: VisitedOrder.Count mismatch vanilla={vanilla.VisitedOrder.Count} fast={fast.VisitedOrder.Count}");
            for (int v = 0; v < vanilla.VisitedOrder.Count; v++)
            {
                Assert(vanilla.VisitedOrder[v] == fast.VisitedOrder[v],
                    $"seed {seed}: VisitedOrder[{v}] mismatch vanilla={vanilla.VisitedOrder[v]} fast={fast.VisitedOrder[v]}");
            }

            if (vanilla.WinnerId != -1) foundCount++;
            if (vanilla.WinnerId == startNode.Id && vanilla.VisitedOrder.Count > 1) startPointSecondCheckWins++;
        }

        Assert(foundCount > 1000, $"fuzz coverage too low: foundCount={foundCount}");
        Assert(nanSeedsTested > 500, $"NaN fuzz coverage too low: nanSeedsTested={nanSeedsTested}");
        Assert(startPointSecondCheckWins > 0, "fuzz must exercise start-point double-check quirk winning on second pop");
    }

    // =========================================================================
    // 5. 2,000-seed differential fuzz test for CoverFindGraphFunc.GetClosestPoint
    // =========================================================================

    private struct ClosestResult
    {
        public int WinnerId;
        public int Iterations;
        public int SafeCoverId;
    }

    private static ClosestResult RunVanillaClosestPoint(
        SimNode startPoint,
        Vec3 pos,
        bool noRestrictions,
        Func<SimNode, bool>? goodFunc,
        int maxIterations)
    {
        var checkedSet = new HashSet<int>();
        var list = new RefNetCalcSortedList<SimNode>();
        SimNode? safeCover = null;
        float lastPower = float.MaxValue;
        int iteration = 0;

        if (goodFunc == null) noRestrictions = true;

        if (startPoint.IsFree && !startPoint.IsSpotted && (noRestrictions || goodFunc!(startPoint)))
        {
            return new ClosestResult { WinnerId = startPoint.Id, Iterations = 0, SafeCoverId = -1 };
        }

        RefEntry<SimNode>? TryAdd(SimNode gp)
        {
            if (checkedSet.Contains(gp.Id)) return null;
            float power = 1f / (gp.Pos - pos).SqrMagnitude;
            var e = new RefEntry<SimNode>(gp, power);
            list.Add(e);
            return e;
        }

        int winner = -1;
        bool CheckPointAndAddMore(SimNode curUsingPoint)
        {
            iteration++;
            if (iteration <= maxIterations && iteration <= 1000)
            {
                if (TryAdd(curUsingPoint) == null)
                {
                    if (list.Count > 0)
                    {
                        return CheckPointAndAddMore(list.TakeFirstAndRemove().Point);
                    }
                    return false;
                }

                // Vanilla passes noRestrictions: false to CheckPointAndAddMore
                if (goodFunc == null || goodFunc(curUsingPoint))
                {
                    if (curUsingPoint.IsFree)
                    {
                        winner = curUsingPoint.Id;
                        return true;
                    }
                }

                if (!curUsingPoint.IsSpotted && curUsingPoint.IsFree)
                {
                    float num = MathF.Abs(49f - (curUsingPoint.Pos - pos).SqrMagnitude);
                    if (num < lastPower)
                    {
                        lastPower = num;
                        safeCover = curUsingPoint;
                    }
                }

                checkedSet.Add(curUsingPoint.Id);
                for (int i = 0; i < curUsingPoint.Neighbors.Count; i++)
                {
                    TryAdd(curUsingPoint.Neighbors[i]);
                }

                if (list.Count == 0) return false;
                return CheckPointAndAddMore(list.TakeFirstAndRemove().Point);
            }
            return false;
        }

        if (CheckPointAndAddMore(startPoint))
        {
            return new ClosestResult { WinnerId = winner, Iterations = iteration, SafeCoverId = safeCover?.Id ?? -1 };
        }

        if (safeCover != null)
        {
            return new ClosestResult { WinnerId = safeCover.Id, Iterations = iteration, SafeCoverId = safeCover.Id };
        }

        if (!noRestrictions)
        {
            return RunVanillaClosestPoint(startPoint, pos, noRestrictions: true, goodFunc: null, maxIterations: 1000);
        }

        return new ClosestResult { WinnerId = -1, Iterations = iteration, SafeCoverId = -1 };
    }

    private static ClosestResult RunFastClosestPoint(
        SimNode startPoint,
        Vec3 pos,
        bool noRestrictions,
        Func<SimNode, bool>? goodFunc,
        int maxIterations,
        CoverMaxHeap<SimNode> heap,
        GenerationVisitedSet checkedSet)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool curNoRestrictions = attempt == 0 ? noRestrictions : true;
            Func<SimNode, bool>? curGoodFunc = attempt == 0 ? goodFunc : null;
            int curMaxIter = attempt == 0 ? maxIterations : BotCoverSearchMath.ClosestPointHardIterationCap;

            if (curGoodFunc == null) curNoRestrictions = true;

            if (startPoint.IsFree && !startPoint.IsSpotted && (curNoRestrictions || curGoodFunc!(startPoint)))
            {
                return new ClosestResult { WinnerId = startPoint.Id, Iterations = 0, SafeCoverId = -1 };
            }

            checkedSet.Reset();
            heap.Clear();
            SimNode? safeCover = null;
            float lastPower = float.MaxValue;
            int iteration = 0;
            int limit = BotCoverSearchMath.GetClosestPointIterationLimit(curMaxIter);
            SimNode curUsingPoint = startPoint;

            while (true)
            {
                iteration++;
                if (iteration > limit) break;

                int curId = curUsingPoint.Id;
                if (checkedSet.Contains(curId))
                {
                    if (heap.Count > 0)
                    {
                        curUsingPoint = heap.PopPoint();
                        continue;
                    }
                    break;
                }

                float curPower = 1f / (curUsingPoint.Pos - pos).SqrMagnitude;
                heap.Push(curUsingPoint, curPower);

                if (curGoodFunc == null || curGoodFunc(curUsingPoint))
                {
                    if (curUsingPoint.IsFree)
                    {
                        heap.Clear();
                        return new ClosestResult { WinnerId = curUsingPoint.Id, Iterations = iteration, SafeCoverId = safeCover?.Id ?? -1 };
                    }
                }

                if (!curUsingPoint.IsSpotted && curUsingPoint.IsFree)
                {
                    float num = MathF.Abs(49f - (curUsingPoint.Pos - pos).SqrMagnitude);
                    if (num < lastPower)
                    {
                        lastPower = num;
                        safeCover = curUsingPoint;
                    }
                }

                checkedSet.TryAdd(curId);
                List<SimNode> neighbors = curUsingPoint.Neighbors;
                for (int i = 0; i < neighbors.Count; i++)
                {
                    SimNode target = neighbors[i];
                    if (!checkedSet.Contains(target.Id))
                    {
                        heap.Push(target, 1f / (target.Pos - pos).SqrMagnitude);
                    }
                }

                if (heap.Count == 0) break;
                curUsingPoint = heap.PopPoint();
            }

            heap.Clear();
            if (safeCover != null)
            {
                return new ClosestResult { WinnerId = safeCover.Id, Iterations = iteration, SafeCoverId = safeCover.Id };
            }

            if (curNoRestrictions)
            {
                return new ClosestResult { WinnerId = -1, Iterations = iteration, SafeCoverId = -1 };
            }
        }

        return new ClosestResult { WinnerId = -1, Iterations = 0, SafeCoverId = -1 };
    }

    private static void TestClosestPointDifferentialFuzz2000Seeds()
    {
        var heap = new CoverMaxHeap<SimNode>(16);
        var checkedSet = new GenerationVisitedSet(64);
        int retryTriggered = 0;

        for (int seed = 0; seed < 2000; seed++)
        {
            var rng = new Random(seed * 6151 + 97);
            SimNode[] nodes = BuildRandomGraph(rng, seed, allowNaNPositions: seed % 17 == 0, out int startIdx);
            SimNode startNode = nodes[startIdx];
            Vec3 targetPos = rng.Next(4) == 0 ? nodes[rng.Next(nodes.Length)].Pos : new Vec3(rng.Next(-20, 21), 0f, rng.Next(-20, 21));

            bool noRestrictions = rng.Next(3) == 0;
            bool hasGoodFunc = rng.Next(4) != 0;
            int minPlace = rng.Next(4);
            Func<SimNode, bool>? goodFunc = hasGoodFunc
                ? n => !n.IsSpotted && n.PlaceId == minPlace && n.CanHideResult
                : null;
            int maxIterations = rng.Next(5) switch
            {
                0 => 0,
                1 => 1 + rng.Next(12),
                2 => 15 + rng.Next(80),
                3 => 1000,
                _ => 2500,
            };

            ClosestResult vanilla = RunVanillaClosestPoint(startNode, targetPos, noRestrictions, goodFunc, maxIterations);
            ClosestResult fast = RunFastClosestPoint(startNode, targetPos, noRestrictions, goodFunc, maxIterations, heap, checkedSet);

            Assert(vanilla.WinnerId == fast.WinnerId,
                $"closest seed {seed}: WinnerId mismatch vanilla={vanilla.WinnerId} fast={fast.WinnerId}");
            Assert(vanilla.Iterations == fast.Iterations,
                $"closest seed {seed}: Iterations mismatch vanilla={vanilla.Iterations} fast={fast.Iterations}");
            Assert(vanilla.SafeCoverId == fast.SafeCoverId,
                $"closest seed {seed}: SafeCoverId mismatch vanilla={vanilla.SafeCoverId} fast={fast.SafeCoverId}");

            if (!noRestrictions && hasGoodFunc && vanilla.SafeCoverId == -1 && vanilla.WinnerId != -1)
            {
                retryTriggered++;
            }
        }

        Assert(retryTriggered > 10, $"closest fuzz should exercise non-safeCover / retry paths (count={retryTriggered})");
    }

    // =========================================================================
    // 6. Live Assembly-CSharp.dll PE metadata target verification
    // =========================================================================

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return envPath;
        }

        foreach (AssemblyMetadataAttribute attr in typeof(BotCoverSearchTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value;
            }
        }

        return @"C:\Games\SPT";
    }

    private sealed class PeMetaVerifier : IDisposable
    {
        private readonly FileStream _fs;
        private readonly PEReader _pe;
        private readonly MetadataReader _mr;
        private readonly Dictionary<string, TypeDefinitionHandle> _types = new(StringComparer.Ordinal);

        public PeMetaVerifier(string dllPath)
        {
            _fs = File.OpenRead(dllPath);
            _pe = new PEReader(_fs);
            _mr = _pe.GetMetadataReader();
            foreach (TypeDefinitionHandle h in _mr.TypeDefinitions)
            {
                _types[BuildFullName(h)] = h;
            }
        }

        private string BuildFullName(TypeDefinitionHandle h)
        {
            TypeDefinition td = _mr.GetTypeDefinition(h);
            string name = _mr.GetString(td.Name);
            TypeDefinitionHandle decl = td.GetDeclaringType();
            if (!decl.IsNil) return BuildFullName(decl) + "+" + name;
            string ns = _mr.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        public void RequireMethod(string typeName, string methodName, int paramCount, string[]? paramNames = null)
        {
            Assert(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (MethodDefinitionHandle mh in td.GetMethods())
            {
                MethodDefinition md = _mr.GetMethodDefinition(mh);
                if (_mr.GetString(md.Name) != methodName) continue;

                BlobReader sig = _mr.GetBlobReader(md.Signature);
                SignatureHeader header = sig.ReadSignatureHeader();
                if (header.IsGeneric) sig.ReadCompressedInteger();
                int actualCount = sig.ReadCompressedInteger();
                if (actualCount != paramCount) continue;

                if (paramNames != null)
                {
                    var actual = new string[paramNames.Length];
                    foreach (ParameterHandle ph in md.GetParameters())
                    {
                        Parameter p = _mr.GetParameter(ph);
                        if (p.SequenceNumber >= 1 && p.SequenceNumber <= paramNames.Length)
                        {
                            actual[p.SequenceNumber - 1] = _mr.GetString(p.Name);
                        }
                    }

                    bool match = true;
                    for (int i = 0; i < paramNames.Length; i++)
                    {
                        if (actual[i] != paramNames[i])
                        {
                            match = false;
                            break;
                        }
                    }
                    if (!match) continue;
                }

                return;
            }

            Assert(false, $"Missing method {typeName}.{methodName}({paramCount} params)");
        }

        public void RequireField(string typeName, string fieldName)
        {
            Assert(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (FieldDefinitionHandle fh in td.GetFields())
            {
                if (_mr.GetString(_mr.GetFieldDefinition(fh).Name) == fieldName) return;
            }
            Assert(false, $"Missing field {typeName}.{fieldName}");
        }

        public void Dispose()
        {
            _pe.Dispose();
            _fs.Dispose();
        }
    }

    private static void TestLiveAssemblyCSharpMetadata()
    {
        string asmPath = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(asmPath))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll PE verification (file not found at " + asmPath + ")");
            return;
        }

        using var pe = new PeMetaVerifier(asmPath);

        // 2A-1: CoverFindGraphSearchData
        pe.RequireMethod("CoverFindGraphSearchData", "GetCover", 1, new[] { "data" });
        pe.RequireField("CoverFindGraphSearchData", "_atCheckList");
        pe.RequireField("CoverFindGraphSearchData", "_checked");
        pe.RequireField("CoverFindGraphSearchData", "_list");

        // 2A-2: CoverFindGraphFunc
        pe.RequireMethod("CoverFindGraphFunc", "GetClosestPoint", 6,
            new[] { "bot", "pos", "noRestrictions", "goodFunc", "printErrorLogsIfFail", "maxIterations" });
        pe.RequireMethod("CoverFindGraphFunc", "GetStartPoint", 3,
            new[] { "bot", "pos", "replaceInfo" });
        pe.RequireField("CoverFindGraphFunc", "_checked");
        pe.RequireField("CoverFindGraphFunc", "_list");
        pe.RequireField("CoverFindGraphFunc", "_doFullLogs");
        pe.RequireField("CoverFindGraphFunc", "_safeCover");
        pe.RequireField("CoverFindGraphFunc", "_lastPower");
        pe.RequireField("CoverFindGraphFunc", "_iteration");

        // 2A-3: PointsSearchHelper
        pe.RequireMethod("PointsSearchHelper", "CanIHide", 6,
            new[] { "posToHide", "wallVector", "positionsIMustCare", "minSDistToEnemy", "useRaycast", "useAng" });
        pe.RequireMethod("PointsSearchHelper", "CanIHideFromPos", 6,
            new[] { "posToHide", "wallVector", "minSDistToEnemy", "useRaycast", "useAng", "carePosition" });
        pe.RequireMethod("PointsSearchHelper", "IsDangerPositionFarEnough", 3,
            new[] { "positionToCheck", "positionsIMustCare", "minSDistToEnemy" });

        // 2A-4: BotCoversData
        pe.RequireMethod("BotCoversData", "CarePositions", 0);
        pe.RequireField("BotData", "_owner");

        // 2A-5: CoverSearchData & DebugCoverPointsLoggerCollector
        pe.RequireMethod("CoverSearchData", "RefreshCollectionInfo", 0);
        pe.RequireMethod("CoverSearchData", "TryDropExtraPlacements", 1, new[] { "currentPointChecksCount" });
        pe.RequireMethod("CoverSearchData", "CalcPowerOnlyDistToBot", 1, new[] { "point" });
        pe.RequireField("CoverSearchData", "Bot");
        pe.RequireField("CoverSearchData", "CenterPos");
        pe.RequireField("CoverSearchData", "CarePositions");
        pe.RequireField("CoverSearchData", "SearchType");
        pe.RequireField("CoverSearchData", "shootType");
        pe.RequireField("CoverSearchData", "CheckShootHide");
        pe.RequireField("CoverSearchData", "Shoot2Point");
        pe.RequireField("CoverSearchData", "MinSDistToCarePos");
        pe.RequireField("CoverSearchData", "UseLineCastToCover");
        pe.RequireField("CoverSearchData", "UseAngCastToCover");
        pe.RequireField("CoverSearchData", "Special");
        pe.RequireField("CoverSearchData", "EnvironmentId");
        pe.RequireField("CoverSearchData", "PlaceInfo");
        pe.RequireField("CoverSearchData", "PointToBeClose");
        pe.RequireField("CoverSearchData", "CloseFriendCover");
        pe.RequireField("CoverSearchData", "DebugCoverPointsDataCollector");
        pe.RequireMethod("CoverSearchData", "get_PointsCheckedTotal", 0);
        pe.RequireMethod("CoverSearchData", "set_PointsCheckedTotal", 1);
        pe.RequireMethod("CoverSearchData", "get_PointsCheckedRay", 0);
        pe.RequireMethod("CoverSearchData", "set_PointsCheckedRay", 1);
        pe.RequireField("CoverSearchDataWithPrefDist", "_preferedDist");
        pe.RequireMethod("CoverSearchDataWithPrefDist", "CalcPowerOnlyDistToBot", 1, new[] { "point" });
        pe.RequireMethod("DebugCoverPointsLoggerCollector", ".ctor", 2, new[] { "bot", "startPos" });
        pe.RequireMethod("DebugCoverPointsLoggerCollector", "IsEnable", 0);
        pe.RequireMethod("DebugCoverPointsLoggerCollector", "LeaveRecursive", 1, new[] { "coverFound" });

        // Supporting EFT types accessed on hot path
        pe.RequireField("BotCoverSearchInfo", "_lastDebug");
        pe.RequireMethod("BotCoverSearchInfo", "get_Type", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_Position", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_Id", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_GoalEnemy", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_Settings", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_LookSensorMask", 0);
        pe.RequireMethod("BotCoverSearchInfo", "get_BotGrenadeController", 0);

        pe.RequireField("GroupPoint", "Id");
        pe.RequireField("GroupPoint", "_position");
        pe.RequireField("GroupPoint", "FirePosition");
        pe.RequireField("GroupPoint", "WallDirection");
        pe.RequireField("GroupPoint", "AlwaysGood");
        pe.RequireField("GroupPoint", "CoverType");
        pe.RequireField("GroupPoint", "Special");
        pe.RequireField("GroupPoint", "IdEnvironment");
        pe.RequireField("GroupPoint", "PlaceId");
        pe.RequireField("GroupPoint", "NeighbourhoodsWays");
        pe.RequireMethod("GroupPoint", "GetById", 1, new[] { "botId" });
        pe.RequireMethod("GroupPoint", "IsFreeById", 1, new[] { "botId" });
        pe.RequireMethod("GroupPoint", "get_IsSpotted", 0);
        pe.RequireMethod("GroupPoint", "get_DefenceLevel", 0);
        pe.RequireField("GroupPointWay", "Target");
        pe.RequireField("CustomNavigationPoint", "CanIShootToEnemy");

        pe.RequireMethod("AICoversLogger", "get_Instance", 0);
        pe.RequireMethod("AICoversLogger", "IsTraceEnable", 0);
        pe.RequireMethod("AILogger", "get_Instance", 0);
        pe.RequireMethod("AILogger", "IsTraceEnable", 0);
        pe.RequireMethod("AIUtility", "CanShootToTarget", 4, new[] { "shootToPoint", "firePos", "mask", "doubleSide" });
        pe.RequireMethod("AIGrenadeHelper", "CanThrowGrenade2", 5, new[] { "from", "trg", "bot", "greandeAng", "maxThrowDistSqrt" });
        pe.RequireMethod("Utils", "NormalizeFastSelf", 1, new[] { "v" });
        pe.RequireMethod("Utils", "IsAngLessNormalized", 3, new[] { "a", "b", "cos" });
        pe.RequireMethod("MyExtensions", "SqrDistance", 2, new[] { "a", "b" });
        pe.RequireField("EFT.BotOwner", "STAY_HEIGHT");

        // Precondition & voxel readiness targets (PreActive / ActiveFail / null-voxel guards)
        pe.RequireField("BotVoxelesPersonalData", "_data");
        pe.RequireMethod("BotVoxelesPersonalData", "Activate", 1, new[] { "data" });
        pe.RequireField("AICoversData", "Voxels");
        pe.RequireField("AIVoxelesData", "VoxelesArray");
        pe.RequireMethod("EFT.BotOwner", "get_BotState", 0);
        pe.RequireMethod("EFT.BotOwner", "get_VoxelesPersonalData", 0);
        pe.RequireMethod("EFT.BotOwner", "get_StartCorePoint", 0);
        pe.RequireMethod("EFT.BotOwner", "get_GetPlayer", 0);
        pe.RequireMethod("EFT.BotOwner", "get_Profile", 0);
        pe.RequireField("EFT.BotOwner", "Memory");
        pe.RequireField("EFT.BotMemory", "BotCurrentCoverInfo");
        pe.RequireMethod("EFT.Player", "get_PlayerBones", 0);
        pe.RequireField("PlayerBones", "BodyTransform");

        // 2B: AICoreController dead-bot leak fix
        pe.RequireMethod("AICoreController", "Update", 0);
        pe.RequireMethod("AICoreController", "Clear", 0);
        pe.RequireField("AICoreController", "_enable");
        pe.RequireField("AICoreController", "_listAgents");
        pe.RequireField("AICoreController", "_listToDel");
        pe.RequireField("AICoreController", "_listOfErrors");
    }

    private static void TestBotCoverSearchSourceInvariants()
    {
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "Client", "Systems", "BotCoverSearchOpt.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert(repoRoot != null, "Could not locate Client/Systems/BotCoverSearchOpt.cs");

        string src = File.ReadAllText(Path.Combine(repoRoot!, "Client", "Systems", "BotCoverSearchOpt.cs"));
        Assert(src.Contains("IsBotReadyForFastCoverSearch", StringComparison.Ordinal)
            && src.Contains("owner.BotState != EBotState.Active", StringComparison.Ordinal)
            && src.Contains("owner.VoxelesPersonalData._data", StringComparison.Ordinal)
            && src.Contains("coversData.Voxels != null", StringComparison.Ordinal)
            && src.Contains("coversData.Voxels.VoxelesArray != null", StringComparison.Ordinal)
            && src.Contains("owner.GetPlayer.PlayerBones == null", StringComparison.Ordinal)
            && src.Contains("owner.GetPlayer.PlayerBones.BodyTransform == null", StringComparison.Ordinal)
            && src.Contains("owner.Memory.BotCurrentCoverInfo == null", StringComparison.Ordinal)
            && src.Contains("owner.StartCorePoint == null", StringComparison.Ordinal),
            "BotCoverSearchOpt must guard BotState == Active, VoxelesPersonalData._data.Voxels.VoxelesArray, PlayerBones.BodyTransform, Memory.BotCurrentCoverInfo, and StartCorePoint before entering the fast path");

        // Verify vanilla GetStartPoint runs BEFORE the RuntimeGate.Fail try block in both prefixes (including pass 1).
        int getCoverIdx = src.IndexOf("private static bool GetCoverPrefix(", StringComparison.Ordinal);
        int getCoverStartIdx = src.IndexOf("CoverFindGraphFunc.GetStartPoint(botInfo, data.CenterPos", getCoverIdx, StringComparison.Ordinal);
        int getCoverTryIdx = src.IndexOf("\n        try\r\n", getCoverIdx, StringComparison.Ordinal);
        if (getCoverTryIdx < 0) getCoverTryIdx = src.IndexOf("\n        try\n", getCoverIdx, StringComparison.Ordinal);
        Assert(getCoverIdx >= 0 && getCoverStartIdx > getCoverIdx && getCoverTryIdx > getCoverStartIdx,
            "GetCoverPrefix must call vanilla GetStartPoint before entering its RuntimeGate.Fail try/catch block");

        int getClosestIdx = src.IndexOf("private static bool GetClosestPointPrefix(", StringComparison.Ordinal);
        int runClosestPassIdx = src.IndexOf("private static CustomNavigationPoint? RunClosestPointPass(", getClosestIdx, StringComparison.Ordinal);
        int getClosestStartIdx = src.IndexOf("CoverFindGraphFunc.GetStartPoint(searchInfo, pos", getClosestIdx, StringComparison.Ordinal);
        int getClosestTryIdx = src.IndexOf("\n            try\r\n", getClosestIdx, StringComparison.Ordinal);
        if (getClosestTryIdx < 0) getClosestTryIdx = src.IndexOf("\n            try\n", getClosestIdx, StringComparison.Ordinal);
        Assert(getClosestIdx >= 0 && runClosestPassIdx > getClosestIdx && getClosestStartIdx > getClosestIdx && getClosestTryIdx > getClosestStartIdx && getClosestTryIdx < runClosestPassIdx,
            "GetClosestPointPrefix must call vanilla GetStartPoint outside RuntimeGate.Fail try/catch for both pass 0 and pass 1");
        int nextSectionIdx = src.IndexOf("private static bool CanIHidePrefix(", runClosestPassIdx, StringComparison.Ordinal);
        Assert(nextSectionIdx > runClosestPassIdx
            && !src.Substring(runClosestPassIdx, nextSectionIdx - runClosestPassIdx).Contains("GetStartPoint(", StringComparison.Ordinal),
            "RunClosestPointPass must not invoke vanilla GetStartPoint inside RuntimeGate.Fail try/catch");
    }
}
