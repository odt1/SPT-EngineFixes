using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace EngineFixes.Core.JitPrewarm;

internal sealed class JitMethodEntry
{
    internal JitMethodEntry(string key, JitMethodKey parsedKey, int tier, long sequence, bool quarantined)
    {
        Key = key;
        ParsedKey = parsedKey;
        Tier = tier;
        Sequence = sequence;
        Quarantined = quarantined;
    }

    internal string Key { get; }
    internal JitMethodKey ParsedKey { get; }
    internal int Tier { get; set; }
    internal long Sequence { get; set; }
    internal bool Quarantined { get; set; }
    internal bool Evicted { get; set; }
}

internal readonly struct JitMethodEntrySnapshot
{
    internal JitMethodEntrySnapshot(string key, int tier, long sequence, bool quarantined)
    {
        Key = key;
        Tier = tier;
        Sequence = sequence;
        Quarantined = quarantined;
    }

    internal string Key { get; }
    internal int Tier { get; }
    internal long Sequence { get; }
    internal bool Quarantined { get; }
}

/// <summary>
/// Persisted set of recorded JIT methods, keyed by canonical <see cref="JitMethodKey"/> text.
/// Wire-compatible with <c>#ftj-methods\t1</c>. Single-threaded; produces immutable snapshots for off-thread saving.
/// </summary>
internal sealed class JitMethodStore
{
    internal const int FormatVersion = 1;
    internal const string HeaderTag = "#ftj-methods";
    internal const int MaxEntries = 200_000;

    private const string ColumnsComment = "#key\ttier\tsequence\tquarantined";
    private const long SequenceRenumberThreshold = long.MaxValue - 1_000_000L;
    private static readonly char[] TabSeparator = { '\t' };

    private readonly Dictionary<string, JitMethodEntry> _entries = new(StringComparer.Ordinal);
    private long _nextSequence;
    private long _changeVersion;

    internal int Count => _entries.Count;
    internal bool Dirty { get; private set; }
    internal long ChangeVersion => _changeVersion;

    /// <summary>
    /// Adds or promotes an entry from a pre-parsed <see cref="JitMethodKey"/>.
    /// Returns true when the store changed.
    /// </summary>
    internal bool Add(JitMethodKey parsedKey, int tier)
    {
        if (parsedKey == null)
            throw new ArgumentNullException(nameof(parsedKey));
        return AddInternal(parsedKey.ToString(), parsedKey, tier);
    }

    /// <summary>
    /// Parses and adds or promotes an entry by key text. Rejects malformed/control-char keys.
    /// </summary>
    internal bool Add(string key, int tier)
    {
        if (string.IsNullOrEmpty(key) || !JitMethodKey.TryParse(key, out JitMethodKey? parsed) || parsed == null)
            throw new ArgumentException("Key is not a valid JitMethodKey.", nameof(key));

        return AddInternal(parsed.ToString(), parsed, tier);
    }

    private bool AddInternal(string canonicalKey, JitMethodKey parsedKey, int tier)
    {
        if (tier is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(tier));

        if (_entries.TryGetValue(canonicalKey, out JitMethodEntry? existing))
        {
            if (tier >= existing.Tier)
                return false;

            existing.Tier = tier;
            MarkDirty();
            return true;
        }

        if (_entries.Count >= MaxEntries)
        {
            if (tier != 0 || !EvictOldestTier1())
                return false;
        }

        if (_nextSequence >= SequenceRenumberThreshold)
            RenumberSequences();

        _entries.Add(canonicalKey, new JitMethodEntry(canonicalKey, parsedKey, tier, _nextSequence++, false));
        MarkDirty();
        return true;
    }

    internal bool TryGet(string key, out JitMethodEntry? entry) => _entries.TryGetValue(key, out entry);

    internal bool Quarantine(JitMethodEntry entry)
    {
        if (entry == null || entry.Quarantined || entry.Evicted)
            return false;
        if (!_entries.TryGetValue(entry.Key, out JitMethodEntry? current) || !ReferenceEquals(current, entry))
            return false;

        entry.Quarantined = true;
        MarkDirty();
        return true;
    }

    internal bool Evict(JitMethodEntry entry)
    {
        if (entry == null || entry.Evicted)
            return false;
        if (!_entries.TryGetValue(entry.Key, out JitMethodEntry? current) || !ReferenceEquals(current, entry))
            return false;

        _entries.Remove(entry.Key);
        entry.Evicted = true;
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Removes entries whose declaring assembly OR any generic type/method argument belongs to
    /// <paramref name="excludedAssemblies"/>.
    /// </summary>
    internal int RemoveExcludedAssemblies(ISet<string> excludedAssemblies)
    {
        if (excludedAssemblies == null || excludedAssemblies.Count == 0 || _entries.Count == 0)
            return 0;

        var toRemove = new List<JitMethodEntry>();
        foreach (JitMethodEntry entry in _entries.Values)
        {
            if (entry.ParsedKey.ReferencesAnyAssembly(excludedAssemblies))
                toRemove.Add(entry);
        }

        for (int i = 0; i < toRemove.Count; i++)
            Evict(toRemove[i]);

        return toRemove.Count;
    }

    internal JitMethodEntry[] BuildPrewarmOrder(out int quarantined)
    {
        quarantined = 0;
        var order = new List<JitMethodEntry>(_entries.Count);
        foreach (JitMethodEntry entry in _entries.Values)
        {
            if (entry.Quarantined)
                quarantined++;
            else
                order.Add(entry);
        }

        order.Sort(static (a, b) =>
        {
            int byTier = a.Tier.CompareTo(b.Tier);
            if (byTier != 0)
                return byTier;
            int bySeq = a.Sequence.CompareTo(b.Sequence);
            return bySeq != 0 ? bySeq : string.CompareOrdinal(a.Key, b.Key);
        });

        return order.ToArray();
    }

    /// <summary>
    /// Linear O(N) main-thread snapshot with zero sorting or intermediate lists.
    /// Callers sort off-thread via <see cref="SortSnapshot"/> before serialization.
    /// </summary>
    internal JitMethodEntrySnapshot[] SnapshotForSave(out long capturedVersion)
    {
        capturedVersion = _changeVersion;
        var result = new JitMethodEntrySnapshot[_entries.Count];
        int i = 0;
        foreach (JitMethodEntry e in _entries.Values)
        {
            result[i++] = new JitMethodEntrySnapshot(e.Key, e.Tier, e.Sequence, e.Quarantined);
        }
        return result;
    }

    internal static void SortSnapshot(JitMethodEntrySnapshot[] snapshot)
    {
        if (snapshot.Length > 1)
            Array.Sort(snapshot, default(SnapshotSequenceComparer));
    }

    private readonly struct SnapshotSequenceComparer : IComparer<JitMethodEntrySnapshot>
    {
        public int Compare(JitMethodEntrySnapshot a, JitMethodEntrySnapshot b)
        {
            int bySeq = a.Sequence.CompareTo(b.Sequence);
            return bySeq != 0 ? bySeq : string.CompareOrdinal(a.Key, b.Key);
        }
    }

    internal void MarkClean() => Dirty = false;

    internal void ForceDirty() => MarkDirty();

    internal void MarkCleanIfUnchanged(long capturedVersion)
    {
        if (_changeVersion == capturedVersion)
            Dirty = false;
    }

    internal void Write(TextWriter writer)
    {
        JitMethodEntrySnapshot[] snapshot = SnapshotForSave(out _);
        SortSnapshot(snapshot);
        WriteSnapshot(writer, snapshot);
    }

    internal static void WriteSnapshot(TextWriter writer, IReadOnlyList<JitMethodEntrySnapshot> snapshot)
    {
        writer.Write(HeaderTag);
        writer.Write('\t');
        writer.Write(FormatVersion.ToString(CultureInfo.InvariantCulture));
        writer.Write('\n');
        writer.Write(ColumnsComment);
        writer.Write('\n');

        for (int i = 0; i < snapshot.Count; i++)
        {
            JitMethodEntrySnapshot entry = snapshot[i];
            writer.Write(entry.Key);
            writer.Write('\t');
            writer.Write(entry.Tier == 0 ? '0' : '1');
            writer.Write('\t');
            writer.Write(entry.Sequence.ToString(CultureInfo.InvariantCulture));
            writer.Write('\t');
            writer.Write(entry.Quarantined ? '1' : '0');
            writer.Write('\n');
        }
    }

    internal static JitMethodStore Read(TextReader reader, out int malformedLines)
    {
        malformedLines = 0;
        var store = new JitMethodStore();
        string? line;
        do
        {
            line = reader.ReadLine();
        }
        while (line != null && line.Length == 0);

        if (line == null)
            return store;

        string[] header = line.Split(TabSeparator);
        if (header.Length != 2 || !string.Equals(header[0], HeaderTag, StringComparison.Ordinal))
            throw new InvalidDataException("Not a JIT method cache (missing '" + HeaderTag + "' header).");

        if (!int.TryParse(header[1], NumberStyles.None, CultureInfo.InvariantCulture, out int version) || version != FormatVersion)
            throw new InvalidDataException("Unsupported JIT method cache format version '" + header[1] + "' (expected " + FormatVersion + ").");

        bool modified = false;
        long maxSequence = -1;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0 || line[0] == '#')
                continue;

            if (!TryParseEntry(line, out JitMethodEntry? entry, out bool nonCanonical) || entry == null)
            {
                malformedLines++;
                continue;
            }

            if (nonCanonical)
                modified = true;

            if (entry.Sequence > maxSequence)
                maxSequence = entry.Sequence;

            if (store._entries.TryGetValue(entry.Key, out JitMethodEntry? existing))
            {
                existing.Tier = Math.Min(existing.Tier, entry.Tier);
                existing.Sequence = Math.Min(existing.Sequence, entry.Sequence);
                existing.Quarantined |= entry.Quarantined;
                modified = true;
            }
            else if (store._entries.Count < MaxEntries)
            {
                store._entries.Add(entry.Key, entry);
            }
            else if (entry.Tier == 0 && store.EvictOldestTier1())
            {
                store._entries.Add(entry.Key, entry);
                modified = true;
            }
            else
            {
                modified = true;
            }
        }

        if (maxSequence >= SequenceRenumberThreshold)
        {
            store.RenumberSequences();
            modified = true;
        }
        else
        {
            store._nextSequence = maxSequence + 1;
        }

        store.Dirty = malformedLines > 0 || modified;
        if (store.Dirty)
            store._changeVersion = 1;
        return store;
    }

    private void MarkDirty()
    {
        Dirty = true;
        _changeVersion++;
    }

    private bool EvictOldestTier1()
    {
        JitMethodEntry? oldest = null;
        foreach (JitMethodEntry entry in _entries.Values)
        {
            if (entry.Tier != 1 || entry.Quarantined)
                continue;
            if (oldest == null || entry.Sequence < oldest.Sequence)
                oldest = entry;
        }

        if (oldest == null)
            return false;

        _entries.Remove(oldest.Key);
        oldest.Evicted = true;
        return true;
    }

    private void RenumberSequences()
    {
        var ordered = new List<JitMethodEntry>(_entries.Values);
        ordered.Sort(static (a, b) =>
        {
            int bySeq = a.Sequence.CompareTo(b.Sequence);
            return bySeq != 0 ? bySeq : string.CompareOrdinal(a.Key, b.Key);
        });

        for (int i = 0; i < ordered.Count; i++)
            ordered[i].Sequence = i;

        _nextSequence = ordered.Count;
    }

    private static bool TryParseEntry(string line, out JitMethodEntry? entry, out bool nonCanonical)
    {
        entry = null;
        nonCanonical = false;
        string[] fields = line.Split(TabSeparator);
        if (fields.Length != 4
            || !JitMethodKey.TryParse(fields[0], out JitMethodKey? parsed)
            || parsed == null
            || fields[1] is not ("0" or "1")
            || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long sequence)
            || fields[3] is not ("0" or "1"))
        {
            return false;
        }

        string canonical = parsed.ToString();
        nonCanonical = !string.Equals(canonical, fields[0], StringComparison.Ordinal);
        entry = new JitMethodEntry(canonical, parsed, fields[1] == "0" ? 0 : 1, sequence, fields[3] == "1");
        return true;
    }
}
