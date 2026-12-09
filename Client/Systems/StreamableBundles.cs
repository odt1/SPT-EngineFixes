using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using Comfort.Common;
using EFT.Settings;
using EFT.Settings.Graphics;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Marks the eligible textures of EFT's item and weapon bundles mip-streamable while Unity loads them. An uncompressed
/// bundle stores each Texture2D's serialized <c>m_StreamingMipmaps</c> byte at a fixed file offset; instead of copying or
/// rewriting the bundle, the load is served through a read-only stream over the original file that returns 1 at exactly
/// those offsets (see <see cref="FlagPatchStream"/>). Offsets come from a background scan kept in a small cache file
/// (<see cref="StreamableBundleIndex"/>), so loads never scan: a bundle that is not indexed yet loads natively.
/// </summary>
/// <remarks>
/// Armed once per process, only when the feature, its master switch and EFT's own MipStreaming setting are on and the
/// client is not headless; the prefix itself re-checks the live gates on every load, so the kill switch or the master
/// switch makes new loads native again. The prefix runs at <see cref="Priority.Last"/> and does nothing when an earlier
/// prefix (Rupture's staged clothing bundles) already replaced the load.
/// </remarks>
internal static class StreamableBundles
{
    private const string LogTag = "[StreamableBundles]";
    private const double SweepIntervalMs = 1000;

    private static readonly string[] Folders = { "assets/content/items", "assets/content/weapons" };
    private static readonly ConcurrentQueue<(string Text, bool IsWarning)> Messages = new();
    private static readonly List<OpenBundle> OpenBundles = new();

    private static ManualLogSource? _log;
    private static StreamableBundleIndex? _index;
    private static CancellationTokenSource? _indexing;
    private static bool _initialized;
    private static bool _awaitingSettings;
    private static bool _ioWarningLogged;
    private static bool _sweepWarningLogged;
    private static double _nextSweepMs;
    private static volatile bool _armed;
    private static int _bundlesSinceReport;
    private static int _texturesSinceReport;
    private static int _bundlesTotal;
    private static int _texturesTotal;

    /// <summary>A patched load whose stream must stay open until Unity unloads (or fails to create) the bundle.</summary>
    private sealed class OpenBundle
    {
        internal AssetBundleCreateRequest? Request;
        internal AssetBundle? Bundle;
        internal Stream Stream = null!;
    }

    // -------------------------------------------------------------------------
    // Lifecycle
    // -------------------------------------------------------------------------

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _log = log;

        if (RuntimeGate.IsHeadless)
        {
            LogDetailed("Streamable texture patch not armed and item bundles not scanned: headless client.");
            return;
        }

        if (!RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.MarkItemTexturesStreamable))
        {
            LogDetailed("Streamable texture patch not armed: disabled in the settings. Restart after enabling it.");
            return;
        }

        try
        {
            MethodInfo? load = AccessTools.Method(typeof(AssetBundle), nameof(AssetBundle.LoadFromFileAsync), new[] { typeof(string) });
            if (load?.GetMethodBody() == null)
            {
                RuntimeGate.MarkUnavailable(Settings.MarkItemTexturesStreamable, "disabled: AssetBundle.LoadFromFileAsync(string) not found");
                return;
            }

            // Last: another mod (Rupture) may already substitute this load; then the original does not run.
            harmony.Patch(load, prefix: new HarmonyMethod(typeof(StreamableBundles), nameof(LoadFromFileAsyncPrefix)) { priority = Priority.Last });
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.MarkItemTexturesStreamable, ex, nameof(Init));
            return;
        }

        _initialized = true;
        _awaitingSettings = true;
    }

    public static void Tick()
    {
        if (!_initialized)
            return;

        if (!Messages.IsEmpty)
            DrainMessages();
        if (_awaitingSettings)
            PollSettings();
        if (OpenBundles.Count == 0)
            return;

        double nowMs = Time.realtimeSinceStartupAsDouble * 1000;
        if (nowMs < _nextSweepMs)
            return;
        _nextSweepMs = nowMs + SweepIntervalMs;
        SweepOpenBundles();
    }

    /// <summary>Stops indexing and closes the streams of bundles that are already gone. Never throws.</summary>
    public static void Shutdown()
    {
        _armed = false;
        _awaitingSettings = false;
        CancellationTokenSource? indexing = _indexing;
        _indexing = null;
        if (indexing != null)
        {
            try
            {
                // The scan thread only polls the token, which stays valid after the source is disposed.
                indexing.Cancel();
                indexing.Dispose();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"{LogTag} could not stop the background index: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Bundles still loaded keep reading their stream; leave those open for the process lifetime.
        SweepOpenBundles();

        while (Messages.TryDequeue(out _))
        {
        }

        _index = null;
        _initialized = false;
    }

    /// <summary>
    /// With detailed patch logging, reports how many bundles and textures were loaded patched since the previous
    /// report (menu, hideout and raid loading included) and for the whole session.
    /// </summary>
    public static void OnRaidStart() => ReportCounts("raid start");

    /// <inheritdoc cref="OnRaidStart"/>
    public static void OnRaidEnd() => ReportCounts("raid end");

    private static void ReportCounts(string when)
    {
        if (!_armed)
            return;

        int bundles = Interlocked.Exchange(ref _bundlesSinceReport, 0);
        int textures = Interlocked.Exchange(ref _texturesSinceReport, 0);
        LogDetailed($"{when}: loaded {bundles} bundles with {textures} textures marked streamable since the previous report "
            + $"({Volatile.Read(ref _bundlesTotal)} bundles, {Volatile.Read(ref _texturesTotal)} textures this session).");
    }

    // -------------------------------------------------------------------------
    // Arming
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits for EFT's settings and arms the patch when mip streaming is on there: the flags do nothing otherwise.
    /// Decided once per process, so turning mip streaming on in the game needs a restart. Reads EFT's loaded value
    /// rather than <c>QualitySettings</c> because SPT redirects the settings folder.
    /// </summary>
    private static void PollSettings()
    {
        // SettingsManager is registered only after its Load has run.
        if (!Singleton<SettingsManager>.Instantiated)
            return;
        _awaitingSettings = false;

        try
        {
            GraphicsSettingsGroup group = Singleton<SettingsManager>.Instance?.Graphics?.Settings
                ?? throw new InvalidOperationException("EFT's graphics settings are not available.");
            if (!group.MipStreaming.Value)
            {
                LogDetailed("Streamable texture patch not armed and item bundles not scanned: mip streaming is off in EFT's settings. Restart after enabling it.");
                return;
            }

            _index = new StreamableBundleIndex(Path.Combine(Application.streamingAssetsPath, "Windows"), Folders);
            string indexPath = Path.Combine(BepInEx.Paths.CachePath, "ODT-EngineFixes", "StreamableTextureIndex.txt");
            _armed = true;
            StartIndexing(_index, indexPath);
            LogDetailed("Streamable texture patch armed for " + string.Join(", ", Folders) + "; indexing in the background.");
        }
        catch (Exception ex)
        {
            _armed = false;
            RuntimeGate.Fail(Settings.MarkItemTexturesStreamable, ex, nameof(PollSettings));
        }
    }

    // -------------------------------------------------------------------------
    // Load redirection
    // -------------------------------------------------------------------------

    private static bool LoadFromFileAsyncPrefix(string path, ref AssetBundleCreateRequest __result, bool __runOriginal)
    {
        if (!__runOriginal || !_armed || path == null)
            return true;
        if (!RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.MarkItemTexturesStreamable))
            return true;

        try
        {
            // EFT's MipStreaming setting is read once to arm; the live Unity state decides every load, because
            // the player can turn it off in the graphics settings without a restart (the flags do nothing then).
            if (!QualitySettings.streamingMipmapsActive)
                return true;

            AssetBundleCreateRequest? request = BeginPatchedLoad(path);
            if (request == null)
                return true;
            __result = request;
            return false;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // A file the game cannot be handed as a stream (locked, removed): this bundle loads natively, the feature stays on.
            if (!_ioWarningLogged)
            {
                _ioWarningLogged = true;
                _log?.LogWarning($"{LogTag} skipped {Path.GetFileName(path)}; the original bundle loads: {ex.GetType().Name}: {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.MarkItemTexturesStreamable, ex, nameof(LoadFromFileAsyncPrefix));
            return true;
        }
    }

    /// <summary>Starts a patched load, or returns null when the bundle is out of scope, not indexed yet or has nothing to patch.</summary>
    private static AssetBundleCreateRequest? BeginPatchedLoad(string path)
    {
        long[]? flags = _index?.FindOffsets(path);
        if (flags == null || flags.Length == 0)
            return null;

        var stream = FlagPatchStream.Open(path, flags);
        AssetBundleCreateRequest? request;
        try
        {
            request = AssetBundle.LoadFromStreamAsync(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        // The native call can refuse to start (null request, as EasyBundle also guards): nothing owns the stream then,
        // and the original load runs.
        if (request == null)
        {
            stream.Dispose();
            return null;
        }

        OpenBundles.Add(new OpenBundle { Request = request, Stream = stream });
        Interlocked.Increment(ref _bundlesSinceReport);
        Interlocked.Add(ref _texturesSinceReport, flags.Length);
        Interlocked.Increment(ref _bundlesTotal);
        Interlocked.Add(ref _texturesTotal, flags.Length);
        return request;
    }

    /// <summary>
    /// Closes streams whose bundle was unloaded or failed to load. AssetBundle.Unload is native-only, so poll. Never
    /// throws: an entry is always removed from the list first, so no single entry can wedge the sweep.
    /// </summary>
    private static void SweepOpenBundles()
    {
        for (int i = OpenBundles.Count - 1; i >= 0; i--)
        {
            OpenBundle open = OpenBundles[i];
            bool finished;
            try
            {
                finished = IsFinished(open);
            }
            catch (Exception ex)
            {
                // The state of the bundle is unknown, so its stream is not disposed (the bundle may still read it); it is
                // only dropped here, and the GC closes it once Unity has released it.
                LogSweepFault("query", ex);
                OpenBundles.RemoveAt(i);
                continue;
            }

            if (!finished)
                continue;

            OpenBundles.RemoveAt(i);
            try
            {
                open.Stream.Dispose();
            }
            catch (Exception ex)
            {
                LogSweepFault("dispose", ex);
            }
        }
    }

    /// <summary>True once the bundle failed to load or was unloaded; releases the request as soon as the bundle is captured.</summary>
    private static bool IsFinished(OpenBundle open)
    {
        if (open.Request != null)
        {
            if (!open.Request.isDone)
                return false;
            open.Bundle = open.Request.assetBundle;
            open.Request = null;
        }

        // Unity's liveness check: false for a failed load (null) and for an unloaded bundle (destroyed wrapper, "fake null").
        return !open.Bundle;
    }

    private static void LogSweepFault(string step, Exception ex)
    {
        if (_sweepWarningLogged)
            return;
        _sweepWarningLogged = true;
        _log?.LogWarning($"{LogTag} could not {step} a streamed bundle's stream; it is released without closing: {ex.GetType().Name}: {ex.Message}");
    }

    // -------------------------------------------------------------------------
    // Background index
    // -------------------------------------------------------------------------

    private static void StartIndexing(StreamableBundleIndex index, string indexPath)
    {
        var cancellation = new CancellationTokenSource();
        CancellationToken token = cancellation.Token;
        _indexing = cancellation;
        var thread = new Thread(() => RunIndexing(index, indexPath, token))
        {
            IsBackground = true,
            Priority = System.Threading.ThreadPriority.BelowNormal,
            Name = "ODT texture index",
        };
        thread.Start();
    }

    /// <summary>
    /// Synchronizes the index with the saved cache and the bundles on disk (see <see cref="StreamableBundleIndex.Synchronize"/>);
    /// runs on a background thread (no Unity API, no settings) and reports through <see cref="Messages"/>.
    /// </summary>
    private static void RunIndexing(StreamableBundleIndex index, string indexPath, CancellationToken token)
    {
        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            int workers = StreamableBundleIndex.ScanWorkers;
            double nextReport = 10;
            StreamableBundleIndex.SyncStats stats = index.Synchronize(indexPath, token, workers, StreamableBundleIndex.ScanBundle, known =>
            {
                if (known.Pending == 0)
                    return;
                Messages.Enqueue(($"{LogTag} index: scanning {known.Pending} of {known.Files} bundles on {workers} background threads. "
                    + "Takes a while the first time; later launches rescan only changed bundles. Until a bundle is scanned it loads without the patch.", false));
            }, (done, total) =>
            {
                if (timer.Elapsed.TotalSeconds < nextReport)
                    return;
                nextReport = timer.Elapsed.TotalSeconds + 10;
                Messages.Enqueue(($"{LogTag} index: {done}/{total} scanned ({100 * done / total}%, {timer.Elapsed.TotalSeconds:0} s).", false));
            });

            if (token.IsCancellationRequested)
                return;

            index.Count(out int eligible, out int textures);
            Messages.Enqueue(($"{LogTag} index ready in {timer.Elapsed.TotalSeconds:0.0} s: {stats.Files} bundles ({stats.FromCache} from saved index, "
                + $"{stats.Pruned} stale dropped, {stats.Scanned} scanned, {stats.Failed} unreadable); {eligible} bundles with {textures} eligible textures.", false));
        }
        catch (Exception ex)
        {
            Messages.Enqueue(($"{LogTag} index failed; unindexed bundles load natively: {ex}", true));
        }
    }

    /// <summary>Logs the messages the background thread queued; index chatter only appears with detailed patch logging.</summary>
    private static void DrainMessages()
    {
        while (Messages.TryDequeue(out (string Text, bool IsWarning) message))
        {
            if (message.IsWarning)
                _log?.LogWarning(message.Text);
            else
                LogDetailed(message.Text);
        }
    }

    private static void LogDetailed(string message)
    {
        if (Settings.DetailedPatchLogging.Value)
            _log?.LogInfo(message.StartsWith(LogTag, StringComparison.Ordinal) ? message : $"{LogTag} {message}");
    }
}
