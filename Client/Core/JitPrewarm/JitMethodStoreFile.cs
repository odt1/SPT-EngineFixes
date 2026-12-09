using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Atomic, collision-free, BOM-free UTF-8 persistence for <see cref="JitMethodStore"/>.
/// Uses per-write unique temp files (<c>.tmp.&lt;pid&gt;.&lt;seq&gt;</c>) and <c>MoveFileExW(MOVEFILE_REPLACE_EXISTING)</c>
/// on Windows without <c>FlushFileBuffers</c> stalls, sorts and writes snapshots off the Unity main thread,
/// and cleans up temp files on error.
/// </summary>
internal static class JitMethodStoreFile
{
    private const uint MoveFileReplaceExisting = 0x1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int CurrentPid = GetCurrentPidSafe();
    private static long _tempSeq;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

    internal static JitMethodStore Load(string path, out int malformedLines)
    {
        malformedLines = 0;
        if (!File.Exists(path))
            return new JitMethodStore();

        using var reader = new StreamReader(path, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        return JitMethodStore.Read(reader, out malformedLines);
    }

    /// <summary>
    /// Sorts and writes a snapshot to <paramref name="path"/> via a unique temp file and atomic replace.
    /// Safe to call on a background thread (mutates the caller's owned snapshot array in place for sorting).
    /// </summary>
    internal static void SaveSnapshot(string path, JitMethodEntrySnapshot[] snapshot)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("Cache path must be non-empty.", nameof(path));
        if (snapshot == null)
            throw new ArgumentNullException(nameof(snapshot));

        JitMethodStore.SortSnapshot(snapshot);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        long seq = Interlocked.Increment(ref _tempSeq);
        string temp = path + ".tmp." + CurrentPid.ToString(CultureInfo.InvariantCulture) + "." + seq.ToString(CultureInfo.InvariantCulture);
        bool moved = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var writer = new StreamWriter(stream, Utf8NoBom, 65536))
            {
                JitMethodStore.WriteSnapshot(writer, snapshot);
                writer.Flush();
            }

            ReplaceFileWithRetry(temp, path);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    internal static void Save(string path, JitMethodStore store)
    {
        JitMethodEntrySnapshot[] snapshot = store.SnapshotForSave(out long version);
        SaveSnapshot(path, snapshot);
        store.MarkCleanIfUnchanged(version);
    }

    private static void ReplaceFileWithRetry(string tempPath, string destPath)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    if (MoveFileExW(tempPath, destPath, MoveFileReplaceExisting))
                        return;

                    int win32 = Marshal.GetLastWin32Error();
                    throw new IOException($"MoveFileExW failed with Win32 error {win32}.", unchecked((int)(0x80070000u | (uint)win32)));
                }

                if (File.Exists(destPath))
                    File.Replace(tempPath, destPath, null, ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, destPath);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(15 * attempt);
            }
        }
    }

    private static int GetCurrentPidSafe()
    {
        try
        {
            return Process.GetCurrentProcess().Id;
        }
        catch
        {
            return 0;
        }
    }
}

/// <summary>
/// Single-lane background store writer that coalesces rapid main-thread save requests, sorts and
/// serializes off the main thread, clears superseded errors on subsequent success, and serializes
/// final shutdown flushes so two writes can never race on <c>MoveFileExW</c>.
/// </summary>
internal sealed class JitAsyncStoreSaver
{
    private readonly object _sync = new();
    private readonly Action<string, JitMethodEntrySnapshot[]> _writeAction;

    private string? _pendingPath;
    private JitMethodEntrySnapshot[]? _pendingSnapshot;
    private long _pendingVersion;
    private bool _workerRunning;
    private bool _stopped;
    private Task? _workerTask;
    private long _lastSavedVersion = -1;
    private Exception? _lastError;
    private volatile bool _hasCompleted;

    internal JitAsyncStoreSaver()
        : this(JitMethodStoreFile.SaveSnapshot)
    {
    }

    /// <summary>Test seam allowing deterministic write/failure injection.</summary>
    internal JitAsyncStoreSaver(Action<string, JitMethodEntrySnapshot[]> writeAction)
    {
        _writeAction = writeAction ?? throw new ArgumentNullException(nameof(writeAction));
    }

    internal bool IsBusy
    {
        get
        {
            lock (_sync)
                return _workerRunning || _pendingSnapshot != null;
        }
    }

    internal void ResetForRestart()
    {
        lock (_sync)
        {
            _stopped = false;
            _pendingPath = null;
            _pendingSnapshot = null;
            _lastSavedVersion = -1;
            _lastError = null;
            _hasCompleted = false;
        }
    }

    internal void Enqueue(string path, JitMethodEntrySnapshot[] snapshot, long version)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("Cache path must be non-empty.", nameof(path));
        if (snapshot == null)
            throw new ArgumentNullException(nameof(snapshot));

        lock (_sync)
        {
            if (_stopped)
                return;

            _pendingPath = path;
            _pendingSnapshot = snapshot;
            _pendingVersion = version;

            if (!_workerRunning)
            {
                _workerRunning = true;
                _workerTask = Task.Run(WorkerLoop);
            }
        }
    }

    /// <summary>Lock-free fast-path check; acquires lock only when a save result is ready.</summary>
    internal bool TryConsumeCompleted(out long savedVersion, out Exception? error)
    {
        if (!_hasCompleted)
        {
            savedVersion = -1;
            error = null;
            return false;
        }

        lock (_sync)
        {
            savedVersion = _lastSavedVersion;
            error = _lastError;
            _lastSavedVersion = -1;
            _lastError = null;
            _hasCompleted = false;
            return savedVersion >= 0 || error != null;
        }
    }

    /// <summary>Waits until all queued saves complete. Returns true if the worker reached idle before <paramref name="timeoutMs"/>.</summary>
    internal bool WaitForIdle(int timeoutMs = 5000)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeoutMs) * (Stopwatch.Frequency / 1000.0));
        while (true)
        {
            Task? task;
            lock (_sync)
            {
                if (!_workerRunning && _pendingSnapshot == null)
                    return true;
                task = _workerTask;
            }

            int remainingMs = (int)Math.Max(0L, (deadline - Stopwatch.GetTimestamp()) * 1000L / Stopwatch.Frequency);
            if (remainingMs <= 0)
            {
                lock (_sync)
                    return !_workerRunning && _pendingSnapshot == null;
            }

            if (task != null)
            {
                try
                {
                    task.Wait(remainingMs);
                }
                catch
                {
                    // Observed via TryConsumeCompleted.
                }
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>
    /// Enqueues an optional final snapshot, blocks further <see cref="Enqueue"/> calls, and waits for
    /// the single writer lane to drain cleanly so no background save can overwrite a later write.
    /// </summary>
    internal bool FlushAndStop(string? finalPath, JitMethodEntrySnapshot[]? finalSnapshot, long finalVersion, int timeoutMs = 5000)
    {
        lock (_sync)
        {
            if (!string.IsNullOrEmpty(finalPath) && finalSnapshot != null)
            {
                _pendingPath = finalPath;
                _pendingSnapshot = finalSnapshot;
                _pendingVersion = finalVersion;

                if (!_workerRunning)
                {
                    _workerRunning = true;
                    _workerTask = Task.Run(WorkerLoop);
                }
            }

            _stopped = true;
        }

        return WaitForIdle(timeoutMs);
    }

    private void WorkerLoop()
    {
        while (true)
        {
            string? path;
            JitMethodEntrySnapshot[]? snapshot;
            long version;

            lock (_sync)
            {
                path = _pendingPath;
                snapshot = _pendingSnapshot;
                version = _pendingVersion;
                _pendingPath = null;
                _pendingSnapshot = null;

                if (path == null || snapshot == null)
                {
                    _workerRunning = false;
                    return;
                }
            }

            try
            {
                _writeAction(path, snapshot);
                lock (_sync)
                {
                    if (version > _lastSavedVersion)
                        _lastSavedVersion = version;
                    // Clear any earlier unconsumed failure superseded by this successful save.
                    _lastError = null;
                    _hasCompleted = true;
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _lastError = ex;
                    _hasCompleted = true;
                }
            }
        }
    }
}
