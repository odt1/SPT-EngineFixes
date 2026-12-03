using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

// Pure C# helpers compiled into both EngineFixes.Client (netstandard2.1) and
// EngineFixes.Tests (net10.0). Zero Unity/EFT/BepInEx/Newtonsoft dependencies.

internal static class HexParse
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HexDigit(char c)
    {
        if ((uint)(c - '0') <= 9u) return c - '0';
        var lc = (uint)(c | 0x20);
        if (lc - 'a' <= 5u) return (int)(lc - 'a') + 10;
        return -1;
    }

    // Parses exactly `length` strict ASCII hex characters [0-9a-fA-F] into a uint.
    // Returns false on null, out-of-range slice, invalid length, whitespace, sign, or "0x" prefix
    // so callers can fall back to vanilla Convert.ToUInt32 for identical exception/edge behavior.
    internal static bool TryParseHexUInt32(string? s, int offset, int length, out uint result)
    {
        result = 0u;
        if (s == null || offset < 0 || length <= 0 || length > 8 || (uint)(offset + length) > (uint)s.Length)
            return false;

        uint acc = 0u;
        var end = offset + length;
        for (var i = offset; i < end; i++)
        {
            var d = HexDigit(s[i]);
            if (d < 0) return false;
            acc = (acc << 4) | (uint)d;
        }

        result = acc;
        return true;
    }

    // Parses exactly `length` strict ASCII hex characters [0-9a-fA-F] into a ulong.
    internal static bool TryParseHexUInt64(string? s, int offset, int length, out ulong result)
    {
        result = 0uL;
        if (s == null || offset < 0 || length <= 0 || length > 16 || (uint)(offset + length) > (uint)s.Length)
            return false;

        ulong acc = 0uL;
        var end = offset + length;
        for (var i = offset; i < end; i++)
        {
            var d = HexDigit(s[i]);
            if (d < 0) return false;
            acc = (acc << 4) | (uint)d;
        }

        result = acc;
        return true;
    }
}

// O(1) add/remove delegate list preserving exact C# multicast semantics:
//   - FIFO invocation order matching registration order
//   - duplicate single-cast subscriptions allowed; Remove removes the LAST matching occurrence (LIFO)
//     (includes a fallback for partial removal of a combined multicast delegate; callers are expected
//     to subscribe single-cast handlers as standard C# event listeners do)
//   - thread-safe Add / Remove / Snapshot / SnapshotImmutable / Clear
//   - Snapshot returns a fresh array copy; SnapshotImmutable caches an immutable array invalidated
//     on any Add/Remove/Clear so repeated invocations without subscriber churn allocate zero bytes
//   - array-backed doubly-linked list with free-slot reuse: zero per-subscribe/unsubscribe
//     node allocations after initial high-water capacity is reached.
internal sealed class FastDelegateList<TDelegate> where TDelegate : Delegate
{
    private const int MultiSentinel = int.MinValue;

    private struct Node
    {
        public TDelegate? Value;
        public int Prev;
        public int Next;
    }

    private readonly object _sync = new();
    private readonly int _initialCapacity;
    private Node[] _nodes = Array.Empty<Node>();
    private readonly Dictionary<TDelegate, int> _single = new();
    private Dictionary<TDelegate, List<int>>? _dups;
    private TDelegate[]? _cachedSnapshot;
    private int _head = -1;
    private int _tail = -1;
    private int _free = -1;
    private int _used;
    private int _count;

    internal FastDelegateList(int initialCapacity = 16)
    {
        _initialCapacity = initialCapacity < 4 ? 4 : initialCapacity;
    }

    internal int Count
    {
        get
        {
            lock (_sync) return _count;
        }
    }

    internal bool HasSubscribers
    {
        get
        {
            lock (_sync) return _count > 0;
        }
    }

    internal void Add(TDelegate? value)
    {
        if (value == null) return;
        lock (_sync)
        {
            var idx = AllocSlot();
            _nodes[idx].Value = value;
            _nodes[idx].Prev = _tail;
            _nodes[idx].Next = -1;
            if (_tail >= 0) _nodes[_tail].Next = idx;
            else _head = idx;
            _tail = idx;

            if (!_single.TryGetValue(value, out var existing))
            {
                _single.Add(value, idx);
            }
            else if (existing != MultiSentinel)
            {
                _dups ??= new Dictionary<TDelegate, List<int>>();
                _dups[value] = new List<int>(4) { existing, idx };
                _single[value] = MultiSentinel;
            }
            else
            {
                _dups![value].Add(idx);
            }

            _count++;
            _cachedSnapshot = null;
        }
    }

    internal bool Remove(TDelegate? value)
    {
        if (value == null) return false;
        lock (_sync)
        {
            if (_count == 0) return false;

            if (_single.TryGetValue(value, out var idx))
            {
                if (idx != MultiSentinel)
                {
                    _single.Remove(value);
                    UnlinkAndFree(idx);
                    _cachedSnapshot = null;
                    return true;
                }

                var list = _dups![value];
                var lastPos = list.Count - 1;
                idx = list[lastPos];
                list.RemoveAt(lastPos);
                if (list.Count == 1)
                {
                    _single[value] = list[0];
                    _dups.Remove(value);
                }
                else if (list.Count == 0)
                {
                    _single.Remove(value);
                    _dups.Remove(value);
                }

                UnlinkAndFree(idx);
                _cachedSnapshot = null;
                return true;
            }

            // Rare fallback: caller subscribed a multicast delegate (a + b) and removes a sub-part (b).
            // Walk from tail to head so the last matching occurrence is trimmed just like Delegate.Remove.
            for (var cur = _tail; cur >= 0; cur = _nodes[cur].Prev)
            {
                var curVal = _nodes[cur].Value;
                if (curVal == null) continue;
                var updated = (TDelegate?)Delegate.Remove(curVal, value);
                if (ReferenceEquals(updated, curVal)) continue;

                RemoveFromIndex(curVal, cur);
                if (updated == null)
                {
                    UnlinkAndFree(cur);
                }
                else
                {
                    _nodes[cur].Value = updated;
                    InsertIntoIndexPreservingOrder(updated, cur);
                }

                _cachedSnapshot = null;
                return true;
            }

            return false;
        }
    }

    internal TDelegate[]? Snapshot()
    {
        lock (_sync)
        {
            return BuildSnapshotLocked();
        }
    }

    // Returns a cached read-only snapshot array invalidated on any Add/Remove/Clear.
    // Callers MUST NOT mutate the returned array.
    internal TDelegate[]? SnapshotImmutable()
    {
        lock (_sync)
        {
            if (_count == 0) return null;
            if (_cachedSnapshot != null) return _cachedSnapshot;
            var built = BuildSnapshotLocked();
            _cachedSnapshot = built;
            return built;
        }
    }

    internal void Clear()
    {
        lock (_sync)
        {
            if (_used > 0)
            {
                Array.Clear(_nodes, 0, _used);
            }
            _single.Clear();
            _dups?.Clear();
            _cachedSnapshot = null;
            _head = -1;
            _tail = -1;
            _free = -1;
            _used = 0;
            _count = 0;
        }
    }

    private TDelegate[]? BuildSnapshotLocked()
    {
        if (_count == 0) return null;
        var result = new TDelegate[_count];
        var n = 0;
        for (var cur = _head; cur >= 0; cur = _nodes[cur].Next)
        {
            var val = _nodes[cur].Value;
            if (val != null) result[n++] = val;
        }

        if (n == result.Length) return result;
        if (n == 0) return null;
        Array.Resize(ref result, n);
        return result;
    }

    private int AllocSlot()
    {
        if (_free >= 0)
        {
            var idx = _free;
            _free = _nodes[idx].Next;
            return idx;
        }

        if (_used == _nodes.Length)
        {
            var nextCap = _nodes.Length == 0 ? _initialCapacity : _nodes.Length * 2;
            Array.Resize(ref _nodes, nextCap);
        }

        return _used++;
    }

    private void UnlinkAndFree(int idx)
    {
        var prev = _nodes[idx].Prev;
        var next = _nodes[idx].Next;
        if (prev >= 0) _nodes[prev].Next = next;
        else _head = next;
        if (next >= 0) _nodes[next].Prev = prev;
        else _tail = prev;

        _nodes[idx].Value = null;
        _nodes[idx].Prev = -1;
        _nodes[idx].Next = _free;
        _free = idx;
        _count--;
    }

    private void RemoveFromIndex(TDelegate key, int idx)
    {
        if (!_single.TryGetValue(key, out var existing)) return;
        if (existing != MultiSentinel)
        {
            if (existing == idx) _single.Remove(key);
            return;
        }

        var list = _dups![key];
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] == idx)
            {
                list.RemoveAt(i);
                break;
            }
        }

        if (list.Count == 1)
        {
            _single[key] = list[0];
            _dups.Remove(key);
        }
        else if (list.Count == 0)
        {
            _single.Remove(key);
            _dups.Remove(key);
        }
    }

    private void InsertIntoIndexPreservingOrder(TDelegate key, int idx)
    {
        if (!_single.TryGetValue(key, out var existing))
        {
            _single.Add(key, idx);
            return;
        }

        List<int> list;
        if (existing != MultiSentinel)
        {
            _dups ??= new Dictionary<TDelegate, List<int>>();
            list = new List<int>(4);
            if (IsBefore(existing, idx))
            {
                list.Add(existing);
                list.Add(idx);
            }
            else
            {
                list.Add(idx);
                list.Add(existing);
            }
            _dups[key] = list;
            _single[key] = MultiSentinel;
            return;
        }

        list = _dups![key];
        var insertAt = list.Count;
        while (insertAt > 0 && IsBefore(idx, list[insertAt - 1]))
        {
            insertAt--;
        }
        list.Insert(insertAt, idx);
    }

    private bool IsBefore(int a, int b)
    {
        for (var cur = _head; cur >= 0; cur = _nodes[cur].Next)
        {
            if (cur == a) return true;
            if (cur == b) return false;
        }
        return false;
    }
}
