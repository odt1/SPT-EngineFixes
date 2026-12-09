using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace EngineFixes.Systems;

/// <summary>
/// Index of the <c>m_StreamingMipmaps</c> file offsets of the bundles under a set of folders, keyed by path relative to
/// the bundle root and validated by file length and last-write time. Pure file/IO logic with no Unity types, so it is
/// compiled by the offline test harness. Thread-safe: scan workers add entries while the main thread looks them up.
/// </summary>
internal sealed class StreamableBundleIndex
{
    private readonly string _directoryRoot;
    private readonly string _sourceRoot;
    private readonly string[] _folders;
    private readonly string[] _roots;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Validation data and offsets of one indexed bundle; an empty offset list means "nothing to patch".</summary>
    internal sealed class Entry
    {
        internal Entry(long length, long ticks, long[] offsets)
        {
            Length = length;
            Ticks = ticks;
            Offsets = offsets;
        }

        internal long Length { get; }

        internal long Ticks { get; }

        internal long[] Offsets { get; }
    }

    /// <param name="sourceRoot">Folder that the index keys are relative to.</param>
    /// <param name="folders">Folders below <paramref name="sourceRoot"/>, '/'-separated, whose <c>*.bundle</c> files are in scope.</param>
    internal StreamableBundleIndex(string sourceRoot, IReadOnlyList<string> folders)
    {
        _directoryRoot = sourceRoot;
        _sourceRoot = Normalize(sourceRoot) + "/";
        _folders = new string[folders.Count];
        _roots = new string[folders.Count];
        for (int i = 0; i < folders.Count; i++)
        {
            _folders[i] = folders[i];
            _roots[i] = Normalize(Path.Combine(sourceRoot, folders[i])) + "/";
        }
    }

    /// <summary>Scan threads: half the logical processors, 1-8 (more threads were slower under Mono).</summary>
    internal static int ScanWorkers => Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2));

    /// <summary>Full path with '/' separators and lowercase, so keys do not depend on how a caller spells a path.</summary>
    internal static string Normalize(string path) => Path.GetFullPath(path).Replace('\\', '/').ToLowerInvariant();

    /// <summary>True when an entry still describes the file it was scanned from.</summary>
    internal static bool IsCurrent(Entry entry, long length, long ticks) => entry.Length == length && entry.Ticks == ticks;

    /// <summary>Index key: path relative to the source root, or null when outside the patched folders.</summary>
    internal string? Key(string path)
    {
        string normalized = Normalize(path);
        foreach (string root in _roots)
        {
            if (normalized.StartsWith(root, StringComparison.Ordinal))
                return normalized.Substring(_sourceRoot.Length);
        }

        return null;
    }

    /// <summary>
    /// Flag offsets for the bundle at <paramref name="path"/>; null when it is out of scope, not indexed yet or its
    /// length or timestamp changed since it was scanned; empty when it has nothing to patch.
    /// </summary>
    internal long[]? FindOffsets(string path)
    {
        string? key = Key(path);
        if (key == null)
            return null;
        return Lookup(key, new FileInfo(path));
    }

    /// <summary>Every <c>*.bundle</c> below the configured folders.</summary>
    internal List<string> EnumerateBundles()
    {
        var files = new List<string>();
        foreach (string folder in _folders)
        {
            string directory = Path.Combine(_directoryRoot, folder);
            if (Directory.Exists(directory))
                files.AddRange(Directory.EnumerateFiles(directory, "*.bundle", SearchOption.AllDirectories));
        }

        return files;
    }

    /// <summary>The files whose index entry is missing or stale.</summary>
    internal List<string> FindPending(IReadOnlyList<string> files)
    {
        var pending = new List<string>();
        foreach (string path in files)
        {
            string? key = Key(path);
            if (key != null && Lookup(key, new FileInfo(path)) == null)
                pending.Add(path);
        }

        return pending;
    }

    /// <summary>Number of bundles with at least one eligible texture, and the total number of eligible textures.</summary>
    internal void Count(out int bundles, out int textures)
    {
        bundles = 0;
        textures = 0;
        lock (_gate)
        {
            foreach (Entry entry in _entries.Values)
            {
                if (entry.Offsets.Length == 0)
                    continue;
                bundles++;
                textures += entry.Offsets.Length;
            }
        }
    }

    /// <summary>Records <paramref name="offsets"/> (ascending) for <paramref name="key"/>.</summary>
    internal void Set(string key, long length, long ticks, long[] offsets)
    {
        lock (_gate)
            _entries[key] = new Entry(length, ticks, offsets);
    }

    private long[]? Lookup(string key, FileInfo info)
    {
        lock (_gate)
            return _entries.TryGetValue(key, out Entry? entry) && IsCurrent(entry, info.Length, info.LastWriteTimeUtc.Ticks) ? entry.Offsets : null;
    }

    // -------------------------------------------------------------------------
    // Scanning
    // -------------------------------------------------------------------------

    /// <summary>Reads the flag offsets of one bundle file; the default <c>finder</c> of <see cref="IndexFiles"/>.</summary>
    internal static long[] ScanBundle(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.RandomAccess);
        return UnityBundleReader.FindStreamableFlagOffsets(stream);
    }

    /// <summary>
    /// Scans the bundles whose index entry is missing or stale on <paramref name="workers"/> below-normal threads
    /// (the calling thread is one of them) and stops early when cancelled. A bundle <paramref name="finder"/> cannot
    /// read is indexed as having nothing to patch. <paramref name="progress"/> runs under the index lock.
    /// </summary>
    /// <returns>The number of bundles scanned.</returns>
    internal int IndexFiles(IReadOnlyList<string> files, CancellationToken token, int workers, Func<string, long[]> finder, Action<int>? progress, out int failed)
    {
        int next = -1;
        int scanned = 0;
        int failures = 0;
        Exception? fault = null;

        void Work()
        {
            try
            {
                int at;
                while (!token.IsCancellationRequested && (at = Interlocked.Increment(ref next)) < files.Count)
                {
                    string path = files[at];
                    string? key = Key(path);
                    if (key == null)
                        continue;
                    var info = new FileInfo(path);
                    if (Lookup(key, info) != null)
                        continue;

                    long[] found;
                    try
                    {
                        found = finder(path);
                    }
                    catch
                    {
                        found = Array.Empty<long>();
                        Interlocked.Increment(ref failures);
                    }

                    lock (_gate)
                    {
                        _entries[key] = new Entry(info.Length, info.LastWriteTimeUtc.Ticks, found);
                        scanned++;
                        progress?.Invoke(scanned);
                    }
                }
            }
            catch (Exception error)
            {
                fault = error;
            }
        }

        var threads = new List<Thread>();
        for (int i = 1; i < Math.Max(1, workers); i++)
        {
            var thread = new Thread(Work)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "ODT texture index " + i,
            };
            thread.Start();
            threads.Add(thread);
        }

        Work();
        foreach (Thread thread in threads)
            thread.Join();

        failed = failures;
        if (fault != null)
            throw new AggregateException("Streamable texture index worker failed", fault);
        return scanned;
    }

    // -------------------------------------------------------------------------
    // Persistence
    // -------------------------------------------------------------------------

    /// <summary>One line per bundle: <c>relative path|length|ticks|offset,offset,...</c>.</summary>
    internal static string FormatLine(string key, Entry entry)
    {
        var builder = new StringBuilder(key.Length + 48 + entry.Offsets.Length * 8);
        builder.Append(key).Append('|')
            .Append(entry.Length.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(entry.Ticks.ToString(CultureInfo.InvariantCulture)).Append('|');
        for (int i = 0; i < entry.Offsets.Length; i++)
        {
            if (i > 0)
                builder.Append(',');
            builder.Append(entry.Offsets[i].ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>Parses a line written by <see cref="FormatLine"/>; false for anything malformed (the line is then ignored).</summary>
    internal static bool TryParseLine(string line, out string key, out Entry entry)
    {
        key = string.Empty;
        entry = null!;
        string[] parts = line.Split('|');
        if (parts.Length != 4
            || parts[0].Length == 0
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks))
        {
            return false;
        }

        var offsets = new List<long>();
        foreach (string text in parts[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
                return false;
            offsets.Add(offset);
        }

        offsets.Sort();
        key = parts[0];
        entry = new Entry(length, ticks, offsets.ToArray());
        return true;
    }

    /// <summary>Loads a saved index (a missing file is empty); returns the number of entries read.</summary>
    internal int Load(string indexPath)
    {
        if (!File.Exists(indexPath))
            return 0;

        int count = 0;
        foreach (string line in File.ReadLines(indexPath))
        {
            if (!TryParseLine(line, out string key, out Entry entry))
                continue;
            lock (_gate)
                _entries[key] = entry;
            count++;
        }

        return count;
    }

    /// <summary>Writes the index next to its final path and swaps it in, so a reader never sees a half-written file.</summary>
    internal void Save(string indexPath)
    {
        var lines = new List<string>();
        lock (_gate)
        {
            foreach (KeyValuePair<string, Entry> pair in _entries)
                lines.Add(FormatLine(pair.Key, pair.Value));
        }

        lines.Sort(StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        string temporary = indexPath + ".tmp";
        File.WriteAllLines(temporary, lines);
        if (File.Exists(indexPath))
            File.Replace(temporary, indexPath, null);
        else
            File.Move(temporary, indexPath);
    }
}
