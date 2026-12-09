using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Atomic, PID-isolated, BOM-free UTF-8 persistence for <see cref="JitMethodStore"/>.
/// Uses <c>MoveFileExW(MOVEFILE_REPLACE_EXISTING)</c> on Windows without <c>FlushFileBuffers</c>
/// stalls, cleans up temp files on error, and provides a serialized background writer so large
/// multi-megabyte caches never hitch the Unity main thread.
/// </summary>
internal static class JitMethodStoreFile
{
    private const uint MoveFileReplaceExisting = 0x1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int CurrentPid = GetCurrentPidSafe();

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
    /// Synchronously writes a snapshot to <paramref name="path"/> via a PID-qualified temp file and
    /// atomic replace. Safe to call on a background thread.
    /// </summary>
    internal static void SaveSnapshot(string path, IReadOnlyList<JitMethodEntrySnapshot> snapshot)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temp = path + ".tmp." + CurrentPid.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
/// Single-lane background store writer that coalesces rapid main-thread save requests so disk writes
/// never overlap and never stall the Unity main thread.
/// </summary>
internal sealed class JitAsyncStoreSaver
{
    private readonly object _sync = new();
    private string? _pendingPath;
    private JitMethodEntrySnapshot[]? _pendingSnapshot;
    private long _pendingVersion;
    private bool _workerRunning;
    private Task? _workerTask;
    private long _lastSavedVersion = -1;
    private Exception? _lastError;

    internal bool IsBusy
    {
        get
        {
            lock (_sync)
                return _workerRunning || _pendingSnapshot != null;
        }
    }

    internal void Enqueue(string path, JitMethodEntrySnapshot[] snapshot, long version)
    {
        lock (_sync)
        {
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

    internal bool TryConsumeCompleted(out long savedVersion, out Exception? error)
    {
        lock (_sync)
        {
            savedVersion = _lastSavedVersion;
            error = _lastError;
            _lastSavedVersion = -1;
            _lastError = null;
            return savedVersion >= 0 || error != null;
        }
    }

    internal void WaitForIdle(int timeoutMs = 5000)
    {
        Task? task;
        lock (_sync)
            task = _workerTask;

        if (task != null)
        {
            try
            {
                task.Wait(timeoutMs);
            }
            catch
            {
                // Observed via TryConsumeCompleted / final sync save.
            }
        }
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
                JitMethodStoreFile.SaveSnapshot(path, snapshot);
                lock (_sync)
                {
                    if (version > _lastSavedVersion)
                        _lastSavedVersion = version;
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _lastError = ex;
                }
            }
        }
    }
}
