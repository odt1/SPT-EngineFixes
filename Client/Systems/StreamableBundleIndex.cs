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
        _sourceRoot = WithTrailingSlash(Normalize(sourceRoot));
        _folders = new string[folders.Count];
        _roots = new string[folders.Count];
        for (int i = 0; i < folders.Count; i++)
        {
            _folders[i] = folders[i];
            _roots[i] = WithTrailingSlash(Normalize(Path.Combine(sourceRoot, folders[i])));
        }
    }

    /// <summary>Scan threads: half the logical processors, 1-8 (more threads were slower under Mono).</summary>
    internal static int ScanWorkers => Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2));

    /// <summary>Full path with '/' separators and lowercase, so keys do not depend on how a caller spells a path. Throws for a path that cannot be resolved.</summary>
    internal static string Normalize(string path) => Path.GetFullPath(path).Replace('\\', '/').ToLowerInvariant();

    private static string WithTrailingSlash(string normalized) => normalized.EndsWith("/", StringComparison.Ordinal) ? normalized : normalized + "/";

    /// <summary>True when an entry still describes the file it was scanned from.</summary>
    internal static bool IsCurrent(Entry entry, long length, long ticks) => entry.Length == length && entry.Ticks == ticks;

    /// <summary>
    /// Index key: path relative to the source root, or null when outside the patched folders or not a usable file
    /// path (empty, malformed, a URI): the game hands this any string, and such a load simply runs natively.
    /// </summary>
    internal string? Key(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string normalized;
        try
        {
            normalized = Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException
            || ex is System.Security.SecurityException)
        {
            return null;
        }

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
        return Lookup(key, path);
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
            if (key != null && TryStamp(path, out long length, out long ticks) && !IsCurrentEntry(key, length, ticks))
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

    private bool IsCurrentEntry(string key, long length, long ticks)
    {
        lock (_gate)
            return _entries.TryGetValue(key, out Entry? entry) && IsCurrent(entry, length, ticks);
    }

    private long[]? Lookup(string key, string path)
    {
        if (!TryStamp(path, out long length, out long ticks))
            return null;
        lock (_gate)
            return _entries.TryGetValue(key, out Entry? entry) && IsCurrent(entry, length, ticks) ? entry.Offsets : null;
    }

    /// <summary>Length and last-write time of a file; false when it does not exist or cannot be stat'ed.</summary>
    private static bool TryStamp(string path, out long length, out long ticks)
    {
        length = 0;
        ticks = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException
            || ex is NotSupportedException || ex is System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// Drops the entries whose bundle is not among <paramref name="files"/> (deleted or out of scope), so they are not
    /// saved again. Callers pass the complete listing; an empty one would drop everything.
    /// </summary>
    /// <returns>The number of entries dropped.</returns>
    internal int Prune(IReadOnlyList<string> files)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in files)
        {
            string? key = Key(path);
            if (key != null)
                present.Add(key);
        }

        lock (_gate)
        {
            var stale = new List<string>();
            foreach (string key in _entries.Keys)
            {
                if (!present.Contains(key))
                    stale.Add(key);
            }

            foreach (string key in stale)
                _entries.Remove(key);
            return stale.Count;
        }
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

                    // A file that vanished or cannot be stat'ed since the listing is skipped (not indexed, retried next launch);
                    // it must not end this worker. The stamp precedes the scan, so a change during the scan reads as stale later.
                    if (!TryStamp(path, out long length, out long ticks))
                        continue;
                    if (IsCurrentEntry(key, length, ticks))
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
                        _entries[key] = new Entry(length, ticks, found);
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

    /// <summary>
    /// Writes the index to a uniquely named temporary file next to its final path and swaps it in, so a reader never
    /// sees a half-written file and concurrent writers (two game instances) cannot share a temporary file.
    /// </summary>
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
        DeleteStaleTemporaries(indexPath);
        string temporary = $"{indexPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllLines(temporary, lines);
            if (File.Exists(indexPath))
                File.Replace(temporary, indexPath, null);
            else
                File.Move(temporary, indexPath);
        }
        finally
        {
            // Only left behind when writing or swapping failed.
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Removes temporaries a killed process left behind (the background index thread dies at exit mid-save). Only files
    /// older than a few minutes, so another game instance's save in progress is never touched.
    /// </summary>
    private static void DeleteStaleTemporaries(string indexPath)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(5);
            foreach (string file in Directory.GetFiles(Path.GetDirectoryName(indexPath)!, Path.GetFileName(indexPath) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // -------------------------------------------------------------------------
    // Synchronisation
    // -------------------------------------------------------------------------

    /// <summary>Counts of one <see cref="Synchronize"/> run.</summary>
    internal sealed class SyncStats
    {
        /// <summary>Bundles found below the configured folders.</summary>
        internal int Files { get; set; }

        /// <summary>Entries read from the saved index.</summary>
        internal int FromCache { get; set; }

        /// <summary>Entries dropped because their bundle no longer exists.</summary>
        internal int Pruned { get; set; }

        /// <summary>Bundles whose entry was missing or stale.</summary>
        internal int Pending { get; set; }

        /// <summary>Bundles scanned this run.</summary>
        internal int Scanned { get; set; }

        /// <summary>Scanned bundles that could not be read (indexed as having nothing to patch).</summary>
        internal int Failed { get; set; }
    }

    /// <summary>
    /// Loads the saved index, drops entries of deleted bundles, scans new or changed bundles and saves the result.
    /// The file at <paramref name="indexPath"/> is only rewritten from an index that was loaded successfully and
    /// changed: a failed load throws before anything is written, and a listing that found no bundle at all (folders
    /// missing or unreadable) prunes nothing, so a valid cache is never replaced by an empty or partial one. When
    /// the scan itself fails, what it finished is saved first, then the failure propagates.
    /// </summary>
    /// <param name="onPending">Runs once the pending bundles are known, before scanning.</param>
    /// <param name="progress">Runs under the index lock after each scanned bundle with (scanned so far, pending).</param>
    internal SyncStats Synchronize(string indexPath, CancellationToken token, int workers, Func<string, long[]> finder, Action<SyncStats>? onPending, Action<int, int>? progress)
    {
        var stats = new SyncStats { FromCache = Load(indexPath) };
        List<string> files = EnumerateBundles();
        stats.Files = files.Count;
        stats.Pruned = files.Count > 0 ? Prune(files) : 0;
        List<string> pending = FindPending(files);
        stats.Pending = pending.Count;
        onPending?.Invoke(stats);

        int done = 0;
        try
        {
            stats.Scanned = IndexFiles(pending, token, workers, finder, count =>
            {
                done = count;
                progress?.Invoke(count, pending.Count);
            }, out int failed);
            stats.Failed = failed;
        }
        catch
        {
            if (done > 0)
                TrySave(indexPath);
            throw;
        }

        // Saved even when cancelled, so a partial scan is not repeated.
        if (stats.Scanned > 0 || stats.Pruned > 0)
            Save(indexPath);
        return stats;
    }

    /// <summary>Best-effort save for the failure path; the original failure is the one that matters.</summary>
    private void TrySave(string indexPath)
    {
        try
        {
            Save(indexPath);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
        }
    }
}
