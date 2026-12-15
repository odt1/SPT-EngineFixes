using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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

// Zero-allocation single-cast detection on Mono via MulticastDelegate.delegates field,
// falling back cleanly to Delegate.GetInvocationList() on non-Mono runtimes (e.g., .NET 10 tests).
internal static class MulticastDelegateHelper
{
    private static readonly Func<MulticastDelegate, Delegate[]?>? _getMonoDelegates = BuildMonoDelegatesGetter();

    private static Func<MulticastDelegate, Delegate[]?>? BuildMonoDelegatesGetter()
    {
        try
        {
            var field = typeof(MulticastDelegate).GetField(
                "delegates",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null || field.FieldType != typeof(Delegate[]))
                return null;

            var dm = new DynamicMethod(
                "EngineFixes_GetMulticastDelegates",
                typeof(Delegate[]),
                new[] { typeof(MulticastDelegate) },
                typeof(MulticastDelegateHelper).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<MulticastDelegate, Delegate[]?>)dm.CreateDelegate(typeof(Func<MulticastDelegate, Delegate[]?>));
        }
        catch
        {
            return null;
        }
    }

    // Returns null when `value` is a standard single-cast delegate (zero allocations on Mono).
    // Otherwise returns the invocation list array (callers MUST NOT mutate the returned array).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Delegate[]? GetMulticastListOrNull(Delegate value)
    {
        var getter = _getMonoDelegates;
        if (getter != null)
        {
            return value is MulticastDelegate md ? getter(md) : null;
        }

        var inv = value.GetInvocationList();
        return inv.Length == 1 && ReferenceEquals(inv[0], value) ? null : inv;
    }
}

// O(1) add/remove delegate list preserving exact C# multicast semantics:
//   - FIFO invocation order matching registration order
//   - multicast inputs are flattened into single-cast nodes on Add (zero alloc for single-cast on Mono)
//   - duplicate subscriptions allowed; Remove removes the LAST matching single-cast or contiguous
//     multicast subsequence (LIFO), matching Delegate.Combine / Delegate.Remove parity
//   - thread-safe Add / TryAdd / Remove / TryRemove / TrySealAndSnapshot / Unseal / SealAndClear /
//     Snapshot / SnapshotImmutable / Clear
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
    private bool _sealed;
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
            AddLocked(value);
        }
    }

    internal bool TryAdd(TDelegate? value)
    {
        lock (_sync)
        {
            if (_sealed) return false;
            if (value != null) AddLocked(value);
            return true;
        }
    }

    internal bool Remove(TDelegate? value)
    {
        if (value == null) return false;
        lock (_sync)
        {
            if (_count == 0) return false;
            return RemoveLocked(value);
        }
    }

    internal bool TryRemove(TDelegate? value, out bool removed)
    {
        lock (_sync)
        {
            if (_sealed)
            {
                removed = false;
                return false;
            }

            removed = value != null && _count > 0 && RemoveLocked(value);
            return true;
        }
    }

    internal bool TrySealAndSnapshot(out TDelegate[]? snapshot)
    {
        lock (_sync)
        {
            if (_sealed)
            {
                snapshot = null;
                return false;
            }

            _sealed = true;
            snapshot = BuildSnapshotLocked();
            return true;
        }
    }

    internal void Unseal()
    {
        lock (_sync)
        {
            _sealed = false;
        }
    }

    internal void SealAndClear()
    {
        lock (_sync)
        {
            _sealed = true;
            ClearLocked();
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
            ClearLocked();
        }
    }

    private void ClearLocked()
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

    private void AddLocked(TDelegate value)
    {
        var list = MulticastDelegateHelper.GetMulticastListOrNull(value);
        if (list == null)
        {
            AddSingleLocked(value);
            return;
        }

        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] is TDelegate item)
            {
                AddSingleLocked(item);
            }
        }
    }

    private void AddSingleLocked(TDelegate value)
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

    private bool RemoveLocked(TDelegate value)
    {
        var list = MulticastDelegateHelper.GetMulticastListOrNull(value);
        if (list == null)
        {
            return RemoveSingleLocked(value);
        }

        if (list.Length == 0)
        {
            return false;
        }

        if (list.Length == 1)
        {
            return list[0] is TDelegate single && RemoveSingleLocked(single);
        }

        var len = list.Length;
        if (_count < len)
        {
            return false;
        }

        // MulticastDelegate.RemoveImpl semantics: remove the right-most contiguous
        // subsequence matching `list[0..len-1]`.
        var remainingFromStart = _count;
        for (var endIdx = _tail; endIdx >= 0 && remainingFromStart >= len; endIdx = _nodes[endIdx].Prev, remainingFromStart--)
        {
            var cur = endIdx;
            var j = len - 1;
            while (j >= 0 && cur >= 0)
            {
                var curVal = _nodes[cur].Value;
                if (curVal == null || !curVal.Equals(list[j]))
                    break;
                cur = _nodes[cur].Prev;
                j--;
            }

            if (j < 0)
            {
                var removeIdx = endIdx;
                for (var k = 0; k < len; k++)
                {
                    var prevIdx = _nodes[removeIdx].Prev;
                    var remVal = _nodes[removeIdx].Value;
                    if (remVal != null)
                    {
                        RemoveFromIndex(remVal, removeIdx);
                    }
                    UnlinkAndFree(removeIdx);
                    removeIdx = prevIdx;
                }

                _cachedSnapshot = null;
                return true;
            }
        }

        return false;
    }

    private bool RemoveSingleLocked(TDelegate value)
    {
        if (!_single.TryGetValue(value, out var idx))
        {
            return false;
        }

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
}

/// <summary>
/// Pure C# (zero-Unity/EFT) helpers for <c>EFT.HandBook.Handbook.CreateNodeTree</c>,
/// compiled into both ODT-EngineFixes and EngineFixes.Tests for exact differential parity testing.
/// </summary>
internal static class HandbookTreeHelper
{
    internal const int MaxTreeDepth = 1024;

    /// <summary>
    /// Computes the exact <c>HandbookNode.Category</c> array that vanilla
    /// <c>HandbookExtensions.GetCategory(node, str = "")</c> produces for a child whose parent has
    /// <paramref name="parentCategory"/> and <paramref name="parentName"/>.
    /// Always allocates a distinct non-empty array per node (matching vanilla's <c>list.ToArray()</c>)
    /// so callers mutating one node's array cannot alias siblings.
    /// </summary>
    internal static string[] BuildChildCategory(string[]? parentCategory, string? parentName)
    {
        int parentLen = parentCategory?.Length ?? 0;
        bool appendName = !string.IsNullOrEmpty(parentName);
        int totalLen = parentLen + (appendName ? 1 : 0);
        if (totalLen == 0)
            return Array.Empty<string>();

        string[] result = new string[totalLen];
        if (parentLen > 0)
            Array.Copy(parentCategory!, 0, result, 0, parentLen);
        if (appendName)
            result[parentLen] = parentName!;
        return result;
    }

    /// <summary>
    /// Wires parent-child links in exact reverse insertion order (<c>count - 1</c> down to <c>0</c>),
    /// replacing vanilla's <c>O(N^2)</c> <c>dictionary.ElementAt(num)</c> reverse loop with <c>O(N)</c>
    /// array indexing while preserving identical orphan logging, cascading reverse removal, and
    /// exception-removal semantics.
    /// </summary>
    internal static void WireParentsReverse<TNode>(
        Dictionary<string, TNode> dictionary,
        string[] orderedKeys,
        TNode[] orderedNodes,
        int count,
        Func<TNode, string?> getParentId,
        Action<TNode, TNode> addChildInitial,
        Action<string>? logMissingParent)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            string id = orderedKeys[i];
            TNode node = orderedNodes[i];
            string? parentId = getParentId(node);
            if (string.IsNullOrEmpty(parentId))
                continue;

            try
            {
                if (dictionary.TryGetValue(parentId!, out TNode? parent) && parent != null)
                {
                    addChildInitial(parent, node);
                }
                else
                {
                    logMissingParent?.Invoke(id);
                    dictionary.Remove(id);
                }
            }
            catch (Exception)
            {
                dictionary.Remove(id);
            }
        }
    }
}
