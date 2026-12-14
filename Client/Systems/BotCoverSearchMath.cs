using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

internal struct CoverHeapEntry<T>
{
    public T Point;
    public float Power;
    public int Order;
}

/// <summary>
/// Reusable value-type binary max-heap with exact <c>NetCalcSortedList&lt;GroupPointSearchData&gt;</c>
/// priority and FIFO tie-breaking semantics.
///
/// For all non-NaN IEEE-754 floats (finite, -0/+0, -Infinity, +Infinity),
/// <see cref="HigherPriority"/> defines a strict total order matching <c>GroupPointSearchData.CompareTo</c>
/// plus FIFO insertion order in O(log N) per Push/Pop with zero per-node heap allocations.
/// If a NaN power is ever encountered, the buffer seamlessly converts in place (zero allocations)
/// to exact <c>NetCalcSortedList.Add</c> linear-scan order until <see cref="Clear"/>.
/// </summary>
internal sealed class CoverMaxHeap<T>
{
    public const int DefaultInitialCapacity = 512;

    private readonly int _initialCapacity;
    private CoverHeapEntry<T>[] _items = Array.Empty<CoverHeapEntry<T>>();
    private int _count;
    private int _nextOrder;
    private bool _nanFallback;

    public CoverMaxHeap(int initialCapacity = DefaultInitialCapacity)
    {
        _initialCapacity = initialCapacity < 4 ? 4 : initialCapacity;
    }

    public int Count => _count;
    public int Capacity => _items.Length;
    public bool IsNaNFallbackActive => _nanFallback;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HigherPriority(in CoverHeapEntry<T> a, in CoverHeapEntry<T> b)
    {
        return a.Power > b.Power || (a.Power == b.Power && a.Order < b.Order);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Push(T point, float power)
    {
        if (_count == _items.Length)
        {
            Grow();
        }

        int order = _nextOrder++;
        if (!_nanFallback && !float.IsNaN(power))
        {
            CoverHeapEntry<T> entry;
            entry.Point = point;
            entry.Power = power;
            entry.Order = order;

            int idx = _count++;
            while (idx > 0)
            {
                int parent = (idx - 1) >> 1;
                if (!HigherPriority(in entry, in _items[parent]))
                {
                    break;
                }
                _items[idx] = _items[parent];
                idx = parent;
            }
            _items[idx] = entry;
            return;
        }

        PushNaNFallback(point, power, order);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T PopPoint()
    {
        return Pop().Point;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CoverHeapEntry<T> Pop()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("CoverMaxHeap is empty.");
        }

        if (_nanFallback)
        {
            return PopNaNFallback();
        }

        CoverHeapEntry<T> top = _items[0];
        int lastIdx = --_count;
        CoverHeapEntry<T> last = _items[lastIdx];
        _items[lastIdx] = default;

        if (lastIdx > 0)
        {
            SiftDownWithCount(0, last, lastIdx);
        }

        return top;
    }

    /// <summary>
    /// Clears all entries and zeroes object references while retaining the backing array for reuse.
    /// </summary>
    public void Clear()
    {
        if (_count > 0)
        {
            Array.Clear(_items, 0, _count);
            _count = 0;
        }
        _nextOrder = 0;
        _nanFallback = false;
    }

    /// <summary>
    /// Clears all entries and drops the backing array completely (raid teardown / shutdown).
    /// </summary>
    public void ClearAndRelease()
    {
        if (_count > 0 && _items.Length > 0)
        {
            Array.Clear(_items, 0, _count);
        }
        _count = 0;
        _nextOrder = 0;
        _nanFallback = false;
        _items = Array.Empty<CoverHeapEntry<T>>();
    }

    private void Grow()
    {
        int newCap = _items.Length == 0 ? _initialCapacity : _items.Length << 1;
        if (newCap <= _items.Length)
        {
            throw new InvalidOperationException("CoverMaxHeap capacity overflow.");
        }

        var next = new CoverHeapEntry<T>[newCap];
        if (_count > 0)
        {
            Array.Copy(_items, 0, next, 0, _count);
        }
        _items = next;
    }

    private void PushNaNFallback(T point, float power, int order)
    {
        if (!_nanFallback)
        {
            ConvertHeapToDescendingList();
            _nanFallback = true;
        }

        // Exact NetCalcSortedList.Add insertion scan:
        // stops at the first element where e.CompareTo(other) == -1 (power > other.Power).
        int insertIdx = _count;
        for (int i = 0; i < _count; i++)
        {
            if (power > _items[i].Power)
            {
                insertIdx = i;
                break;
            }
        }

        if (insertIdx < _count)
        {
            Array.Copy(_items, insertIdx, _items, insertIdx + 1, _count - insertIdx);
        }

        CoverHeapEntry<T> entry;
        entry.Point = point;
        entry.Power = power;
        entry.Order = order;
        _items[insertIdx] = entry;
        _count++;
    }

    private CoverHeapEntry<T> PopNaNFallback()
    {
        CoverHeapEntry<T> top = _items[0];
        int newCount = --_count;
        if (newCount > 0)
        {
            Array.Copy(_items, 1, _items, 0, newCount);
        }
        _items[newCount] = default;
        return top;
    }

    private void ConvertHeapToDescendingList()
    {
        int n = _count;
        if (n <= 1)
        {
            return;
        }

        int remaining = n;
        while (remaining > 1)
        {
            remaining--;
            CoverHeapEntry<T> top = _items[0];
            CoverHeapEntry<T> last = _items[remaining];
            _items[remaining] = top;
            SiftDownWithCount(0, last, remaining);
        }

        Array.Reverse(_items, 0, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SiftDownWithCount(int idx, CoverHeapEntry<T> item, int count)
    {
        int half = count >> 1;
        while (idx < half)
        {
            int child = (idx << 1) + 1;
            int right = child + 1;
            if (right < count && HigherPriority(in _items[right], in _items[child]))
            {
                child = right;
            }

            if (!HigherPriority(in _items[child], in item))
            {
                break;
            }

            _items[idx] = _items[child];
            idx = child;
        }

        _items[idx] = item;
    }
}

/// <summary>
/// O(1) generation-stamped integer visited set with zero-allocation <see cref="Reset"/>.
/// Covers normal cover-point IDs [0, <see cref="MaxArrayCap"/>) in a flat <c>int[]</c> stamp array
/// and falls back lazily to a <see cref="HashSet{T}"/> only for negative or oversized IDs.
/// </summary>
internal sealed class GenerationVisitedSet
{
    public const int DefaultInitialCapacity = 65536;
    public const int MaxArrayCap = 262144;

    private readonly int _initialCapacity;
    private int[] _stamps = Array.Empty<int>();
    private int _gen = 1;
    private HashSet<int>? _overflow;
    private bool _overflowUsed;

    public GenerationVisitedSet(int initialCapacity = DefaultInitialCapacity)
    {
        if (initialCapacity < 16)
        {
            initialCapacity = 16;
        }
        else if (initialCapacity > MaxArrayCap)
        {
            initialCapacity = MaxArrayCap;
        }
        _initialCapacity = initialCapacity;
    }

    internal int CurrentGeneration => _gen;
    internal int StampsLength => _stamps.Length;
    internal bool HasOverflow => _overflow != null;

    internal void ForceGenerationForTest(int generation)
    {
        if (generation < 1)
        {
            generation = 1;
        }
        _gen = generation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset()
    {
        if (_overflowUsed)
        {
            _overflow?.Clear();
            _overflowUsed = false;
        }

        if (_gen == int.MaxValue)
        {
            if (_stamps.Length > 0)
            {
                Array.Clear(_stamps, 0, _stamps.Length);
            }
            _gen = 1;
        }
        else
        {
            _gen++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int id)
    {
        int[] stamps = _stamps;
        if ((uint)id < (uint)stamps.Length)
        {
            return stamps[id] == _gen;
        }
        return _overflowUsed && _overflow != null && _overflow.Contains(id);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(int id)
    {
        int[] stamps = _stamps;
        if ((uint)id < (uint)stamps.Length)
        {
            int gen = _gen;
            if (stamps[id] == gen)
            {
                return false;
            }
            stamps[id] = gen;
            return true;
        }
        return TryAddSlow(id);
    }

    public void Release()
    {
        _stamps = Array.Empty<int>();
        _gen = 1;
        _overflow = null;
        _overflowUsed = false;
    }

    private bool TryAddSlow(int id)
    {
        if ((uint)id < (uint)MaxArrayCap)
        {
            int newSize = _stamps.Length == 0 ? _initialCapacity : _stamps.Length;
            while (newSize <= id)
            {
                int doubled = newSize << 1;
                newSize = (doubled <= 0 || doubled > MaxArrayCap) ? MaxArrayCap : doubled;
            }
            Array.Resize(ref _stamps, newSize);
            _stamps[id] = _gen;
            return true;
        }

        _overflow ??= new HashSet<int>();
        _overflowUsed = true;
        return _overflow.Add(id);
    }
}

/// <summary>
/// Pure C# helper predicates shared between <see cref="BotCoverSearchOpt"/> and offline tests.
/// </summary>
internal static class BotCoverSearchMath
{
    public const int ClosestPointHardIterationCap = 1000;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasSpecialFlags(int pointSpecial, int requiredSpecial)
    {
        return requiredSpecial <= 0 || (pointSpecial & requiredSpecial) == requiredSpecial;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldDropExtraPlacements(bool alreadyDropped, int currentPointChecksCount, int stepToDropExtraPlacements)
    {
        return !alreadyDropped && currentPointChecksCount > stepToDropExtraPlacements && stepToDropExtraPlacements > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWithinCoverCheckBudgets(int pointsCheckedTotal, int maxPointsTotal, int pointsCheckedRay, int maxPointsRay)
    {
        return pointsCheckedTotal <= maxPointsTotal && pointsCheckedRay <= maxPointsRay;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetClosestPointIterationLimit(int maxIterations)
    {
        return maxIterations < ClosestPointHardIterationCap ? maxIterations : ClosestPointHardIterationCap;
    }

    /// <summary>
    /// Exact parity with <c>BotCoversData.CarePositions</c> <c>RemoveWhere</c> predicate:
    /// returns true (filter out) iff <c>sqrDistance &gt; maxCareDistSqr</c> (NaN is kept, matching vanilla).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldFilterCarePosition(float sqrDistance, float maxCareDistSqr)
    {
        return sqrDistance > maxCareDistSqr;
    }
}
