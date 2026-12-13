using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.AssetsManager;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EngineFixes.Systems;

/// <summary>
/// Scene loading work reduction while a map loads: bounded as-ready activation of additional scenes, the
/// experimental parallel scene loader, and skipping the redundant bundle probe for built-in scenes. Every
/// decision is per call or per preset, so no <c>Apply</c>/<c>Tick</c> lifecycle is needed: switching a setting
/// off makes the next preset (or probe) vanilla, and a preset already being scheduled finishes its schedule.
/// </summary>
internal static class SceneLoadOpt
{
    private const string BundleManagerType = "SPT.Custom.Utils.BundleManager";
    private const string AssetsManagerType = "EFT.AssetsManager.AssetsManager";
    private const string SceneOperationType = "EFT.AssetsManager.AssetsManager+LoadSceneOperation";

    private static readonly char[] AmbiguousUriCharacters = { ':', '?', '#', '%', '\\' };

    [ThreadStatic]
    private static int _parallelDepth;

    /// <summary>
    /// Executes in flight on this thread whose parallel flag <see cref="PresetPrefix"/> switched on. The preset can
    /// reach its parallel loader inside <c>Execute</c> itself (scene 0 completing synchronously), before the
    /// finalizer registers it, so <see cref="ParallelPrefix"/> adopts such a preset on the spot.
    /// </summary>
    [ThreadStatic]
    private static int _pendingParallelCommits;

    /// <summary>
    /// Presets switched to the game's parallel loader by <see cref="PresetPrefix"/> and their children. They finish in
    /// that mode whatever the settings do meanwhile, so none is ever left to queue scenes at the 0.9 activation gate.
    /// </summary>
    private static readonly ParallelCommitTracker<LoadScenesFromPresetOperation> ParallelPresets = new(
        static (parent, child) => parent._subPresetsOperations.Contains(child),
        static operation => operation.Completed);

    private static ManualLogSource? _log;
    private static bool _initialized;

    // Scene probe skip state, resolved once in Init.
    private static string _expectedDirectory = string.Empty;
    private static PropertyInfo? _manifestProperty;
    private static FieldInfo? _manifestDetails;
    private static FieldInfo? _registeredBundles;
    private static FieldInfo? _probeSceneField;
    private static int _probeErrorLogged;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _log = log;

        InstallBoundedScenes(harmony);
        InstallParallelScenes(harmony);
        InstallProbeSkip(harmony);

        _initialized = true;
        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo("[SceneLoadOpt] Initialized scene scheduling and probe hooks.");
    }

    public static void Shutdown()
    {
        _initialized = false;
        _parallelDepth = 0;
        _pendingParallelCommits = 0;

        // A committed preset that has not queued its scenes yet would stall once the patches are gone: send it down the native sequential path.
        foreach (LoadScenesFromPresetOperation operation in ParallelPresets.Drain())
            ClearParallelFlag(operation);
    }

    private static void ClearParallelFlag(LoadScenesFromPresetOperation operation)
    {
        operation._loadParallel = false;
        List<LoadScenesFromPresetOperation> children = operation._subPresetsOperations;
        for (int i = 0; i < children.Count; i++)
            ClearParallelFlag(children[i]);
    }

    // -------------------------------------------------------------------------
    // Gates
    // -------------------------------------------------------------------------

    private static bool InMapScope() => LoadingScope.IsMapLoading && RuntimeGate.IsMainThread;

    private static int BoundedWindow()
    {
        if (!LoadingFixes.IsFeatureLive(Settings.ExtraSceneLoadsInFlight))
            return 0;
        int configured = Settings.ExtraSceneLoadsInFlight.Value;
        return configured <= 0 ? 0 : SceneSchedulePolicy.ClampWindow(configured);
    }

    private static bool ParallelEnabled()
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, Settings.ParallelSceneLoading);

    // -------------------------------------------------------------------------
    // Bounded and parallel scheduling
    // -------------------------------------------------------------------------

    private static void InstallBoundedScenes(Harmony harmony)
    {
        try
        {
            Type preset = typeof(LoadScenesFromPresetOperation);
            MethodInfo[] execute = AccessTools.GetDeclaredMethods(preset)
                .Where(m => m.Name == nameof(LoadScenesFromPresetOperation.Execute) && m.GetParameters().Length == 7)
                .ToArray();
            MethodInfo? direct = AccessTools.DeclaredMethod(
                preset,
                nameof(LoadScenesFromPresetOperation.DirectLoadCoroutine),
                new[] { typeof(IList<ResourceKey>), typeof(IProgress<float>) });

            if (execute.Length != 2
                || execute.Any(m => m.GetParameters()[3].Name != "loadInParallelMode" || m.GetParameters()[4].Name != "allowSceneActivation"))
            {
                throw new MissingMethodException("LoadScenesFromPresetOperation.Execute(…7 params…) with loadInParallelMode/allowSceneActivation");
            }

            if (direct == null || direct.ReturnType != typeof(Task))
                throw new MissingMethodException("LoadScenesFromPresetOperation.DirectLoadCoroutine(IList<ResourceKey>, IProgress<float>) : Task");

            var presetPrefix = new HarmonyMethod(typeof(SceneLoadOpt), nameof(PresetPrefix)) { priority = Priority.Last };
            var presetFinalizer = new HarmonyMethod(typeof(SceneLoadOpt), nameof(PresetFinalizer)) { priority = Priority.Last };
            foreach (MethodInfo method in execute)
                harmony.Patch(method, prefix: presetPrefix, finalizer: presetFinalizer);
            harmony.Patch(direct, prefix: new HarmonyMethod(typeof(SceneLoadOpt), nameof(DirectLoadPrefix)));
        }
        catch (Exception ex)
        {
            RuntimeGate.MarkUnavailable(Settings.ExtraSceneLoadsInFlight, $"disabled: scene preset loader not found ({ex.Message})");
            RuntimeGate.MarkUnavailable(Settings.ParallelSceneLoading, "disabled: scene preset loader not found");
        }
    }

    private static void InstallParallelScenes(Harmony harmony)
    {
        if (RuntimeGate.IsUnavailable(Settings.ParallelSceneLoading))
            return;

        try
        {
            MethodInfo? parallel = AccessTools.DeclaredMethod(
                typeof(LoadScenesFromPresetOperation),
                nameof(LoadScenesFromPresetOperation.ParallelLoadCoroutine),
                new[] { typeof(IList<ResourceKey>), typeof(IProgress<float>) });
            Type? assets = AccessTools.TypeByName(AssetsManagerType);
            MethodInfo? loadScene = assets == null
                ? null
                : AccessTools.GetDeclaredMethods(assets).FirstOrDefault(m =>
                    m.Name == "LoadScene" && m.GetParameters().Length == 5 && m.GetParameters()[3].Name == "allowSceneActivation");

            if (parallel == null || parallel.ReturnType != typeof(Task))
                throw new MissingMethodException("LoadScenesFromPresetOperation.ParallelLoadCoroutine(IList<ResourceKey>, IProgress<float>) : Task");
            if (loadScene == null)
                throw new MissingMethodException(AssetsManagerType + ".LoadScene(…, allowSceneActivation, …)");

            harmony.Patch(
                parallel,
                prefix: new HarmonyMethod(typeof(SceneLoadOpt), nameof(ParallelPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(SceneLoadOpt), nameof(ParallelFinalizer)) { priority = Priority.Last });
            harmony.Patch(
                loadScene,
                prefix: new HarmonyMethod(typeof(SceneLoadOpt), nameof(LoadScenePrefix)) { priority = Priority.Last });
        }
        catch (Exception ex)
        {
            RuntimeGate.MarkUnavailable(Settings.ParallelSceneLoading, $"disabled: parallel scene loader not found ({ex.Message})");
        }
    }

    /// <summary>
    /// Chooses the scene scheduling mode for each preset: bounded scheduling needs the serial loop, so it clears
    /// the parallel flag; otherwise the experimental parallel mode forces it. A flag that was already set (a child
    /// preset inherits its parent's) is left alone unless bounded scheduling takes over: a preset committed to
    /// parallel mode is completed in it by <see cref="ParallelPrefix"/>.
    /// </summary>
    private static void PresetPrefix(bool __runOriginal, ref bool loadInParallelMode, bool allowSceneActivation, out bool __state)
    {
        __state = false;
        if (!__runOriginal || !_initialized)
            return;

        ConfigEntryBase blame = Settings.ExtraSceneLoadsInFlight;
        try
        {
            int window = BoundedWindow();
            blame = Settings.ParallelSceneLoading;
            SceneScheduleMode mode = SceneSchedulePolicy.ResolveMode(
                InMapScope(), window, ParallelEnabled(), allowSceneActivation);
            if (mode == SceneScheduleMode.Bounded)
            {
                loadInParallelMode = false;
            }
            else if (mode == SceneScheduleMode.Parallel && !loadInParallelMode)
            {
                loadInParallelMode = true;
                _pendingParallelCommits++;
                __state = true;
            }
            else if (loadInParallelMode && allowSceneActivation && ParallelPresets.HasActive())
            {
                // A child preset inherits _loadParallel = true from its committed parent and can reach
                // ParallelLoadCoroutine synchronously inside Execute before parent._subPresetsOperations.Add(child) runs.
                _pendingParallelCommits++;
                __state = true;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(blame, ex, nameof(PresetPrefix));
        }
    }

    /// <summary>Commits a preset whose parallel flag <see cref="PresetPrefix"/> switched on and closes its pending window.</summary>
    private static void PresetFinalizer(Exception? __exception, LoadScenesFromPresetOperation? __result, bool __state)
    {
        if (!__state)
            return;

        _pendingParallelCommits--;
        if (__exception == null && __result != null && __result._loadParallel)
            ParallelPresets.Commit(__result);
    }

    /// <summary>
    /// Replaces the native one-scene-at-a-time loop (skipping the original) with the bounded scheduler. The first
    /// scene was already loaded by the caller. The additional scenes are started with activation allowed, so each
    /// activates as soon as it is ready instead of in order; the preset's own activation pass then finds them
    /// active, and its progress, completion and child ordering are untouched. The preset still awaits the returned task.
    /// </summary>
    private static bool DirectLoadPrefix(
        bool __runOriginal,
        LoadScenesFromPresetOperation __instance,
        IList<ResourceKey> scenes,
        IProgress<float> progress,
        ref Task __result)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized)
            return true;

        try
        {
            int window = BoundedWindow();
            if (!SceneSchedulePolicy.CanReplace(window > 0, __instance._allowSceneActivation) || !InMapScope())
                return true;

            // The scheduler starts scenes from its own continuations, which must resume on the main thread.
            if (SynchronizationContext.Current == null)
                return true;

            LoadingAttempt? attempt = LoadingScope.Current;
            if (attempt == null)
                return true;

            IAssetsManager manager = __instance._assetsManager;
            List<LoadSceneOperation> nativeOperations = __instance._loadSceneOperations;
            CancellationToken token = __instance._cancellationToken;
            var stats = new SceneScheduleStats();

            // A setting change never aborts a load; when the owning attempt ends the scheduler finishes the remaining scenes sequentially.
            Task run = SceneSchedulePolicy.RunAsync(
                scenes.Count,
                window,
                token,
                () => ReferenceEquals(LoadingScope.Current, attempt) && LoadingScope.IsMapLoading,
                index =>
                {
                    LoadSceneOperation operation = manager.LoadScene(scenes[index], LoadSceneMode.Additive, true, null);

                    // Keep every original operation for native error aggregation, final activation/progress accounting and unloading.
                    nativeOperations.Add(operation);
                    return AwaitOperation(operation);
                },
                progress,
                stats);
            __result = Settings.DetailedPatchLogging.Value ? LogOutcomeAsync(run, stats) : run;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ExtraSceneLoadsInFlight, ex, nameof(DirectLoadPrefix));
            return true;
        }
    }

    private static async Task LogOutcomeAsync(Task run, SceneScheduleStats stats)
    {
        try
        {
            await run.ConfigureAwait(false);
        }
        finally
        {
            _log?.LogInfo(
                $"[SceneLoadOpt] Bounded scene scheduling {stats.Outcome}: requested {stats.Requested}, window {stats.Window}, "
                + $"submitted {stats.Submitted}, completed {stats.Completed}, peak {stats.Peak}.");
        }
    }

    private static Task AwaitOperation(IOperation operation)
    {
        if (operation.Completed)
            return Task.CompletedTask;

        var completion = new TaskCompletionSource<bool>();
        int completed = 0;
        Action? complete = null;
        complete = () =>
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
                return;
            operation.CompletedEvent -= complete;
            completion.TrySetResult(true);
        };
        operation.CompletedEvent += complete;

        // Native events normally run on the main thread; cover a completion between the check and the subscription.
        if (operation.Completed)
            complete();
        return completion.Task;
    }

    private static void ParallelPrefix(bool __runOriginal, LoadScenesFromPresetOperation __instance, out bool __state)
    {
        __state = false;
        if (!__runOriginal || !__instance._allowSceneActivation)
            return;

        try
        {
            // Only presets committed to this mode by PresetPrefix; a preset the game or another mod set to parallel stays native.
            // Inside such an Execute the preset is not registered yet: adopt the one whose flag is on.
            if (ParallelPresets.TryClaim(__instance)
                || (_pendingParallelCommits > 0 && __instance._loadParallel && AdoptPending(__instance)))
            {
                _parallelDepth++;
                __state = true;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ParallelSceneLoading, ex, nameof(ParallelPrefix));
        }
    }

    private static bool AdoptPending(LoadScenesFromPresetOperation operation)
    {
        ParallelPresets.Commit(operation);
        return true;
    }

    /// <summary>Closes the tag on the synchronous kickoff of the native parallel loader (its first await ends the window).</summary>
    private static Exception? ParallelFinalizer(Exception? __exception, bool __state)
    {
        if (__state)
            _parallelDepth--;
        return __exception;
    }

    /// <summary>
    /// The native parallel loader queues every additional scene before awaiting any. Holding those scenes at
    /// 0.9 would stall Unity's queue, so the scenes of a committed preset activate as ready, whatever the
    /// settings say by now.
    /// </summary>
    private static void LoadScenePrefix(bool __runOriginal, ref bool allowSceneActivation)
    {
        if (__runOriginal && _parallelDepth > 0)
            allowSceneActivation = true;
    }

    // -------------------------------------------------------------------------
    // Built-in scene bundle probe skip
    // -------------------------------------------------------------------------

    /// <summary>
    /// Redirects only the preliminary bundle request in the native scene coroutine. A built-in scene has no
    /// bundle file, so the request always fails after disk and manifest lookups; skipping it returns a failed
    /// operation the caller already ignores.
    /// </summary>
    private static void InstallProbeSkip(Harmony harmony)
    {
        try
        {
            Type? bundleManager = AccessTools.TypeByName(BundleManagerType);
            _registeredBundles = bundleManager == null ? null : AccessTools.Field(bundleManager, "Bundles");
            if (_registeredBundles == null || !_registeredBundles.IsStatic || !typeof(IDictionary).IsAssignableFrom(_registeredBundles.FieldType))
            {
                _log?.LogWarning("[SceneLoadOpt] Built-in scene probe skip disabled: SPT.Custom BundleManager.Bundles not found.");
                return;
            }

            _manifestProperty = typeof(BundlesManager).GetProperty(nameof(BundlesManager.Manifest));
            _manifestDetails = _manifestProperty == null ? null : AccessTools.Field(_manifestProperty.PropertyType, "m_Details");
            MethodInfo? native = AccessTools.DeclaredMethod(
                typeof(BundlesManager), nameof(BundlesManager.LoadBundleAsync), new[] { typeof(string), typeof(bool) });
            Type? sceneOperation = AccessTools.TypeByName(SceneOperationType);
            MethodInfo? coroutine = sceneOperation == null
                ? null
                : AccessTools.GetDeclaredMethods(sceneOperation).SingleOrDefault(m => m.Name == "Coroutine" && m.GetParameters().Length == 6);
            MethodInfo? moveNext = coroutine?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                .GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            FieldInfo? sceneField = moveNext?.DeclaringType?.GetField("sceneName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            if (_manifestDetails == null || !typeof(IDictionary).IsAssignableFrom(_manifestDetails.FieldType)
                || native == null || moveNext == null || sceneField == null)
            {
                _log?.LogWarning("[SceneLoadOpt] Built-in scene probe skip disabled: scene bundle request or scene coroutine not found.");
                return;
            }

            _probeSceneField = sceneField;

            _expectedDirectory = Path.GetFullPath(Path.Combine(Application.streamingAssetsPath, "Windows")).TrimEnd('/', '\\');

            // Priority.Last so timing probes from other mods still see the native call first.
            harmony.Patch(
                moveNext,
                ilmanipulator: new HarmonyMethod(typeof(SceneLoadOpt), nameof(ProbeManipulator)) { priority = Priority.Last });
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[SceneLoadOpt] Built-in scene probe skip disabled: {ex.Message}");
        }
    }

    private static void ProbeManipulator(ILContext il)
    {
        MethodInfo native = AccessTools.DeclaredMethod(
            typeof(BundlesManager), nameof(BundlesManager.LoadBundleAsync), new[] { typeof(string), typeof(bool) })!;
        MethodInfo replacement = AccessTools.Method(typeof(SceneLoadOpt), nameof(LoadBundleProbe));
        int replaced = _probeSceneField == null ? 0 : SceneProbeIlPatcher.ReplaceCallAppendingThisField(il, native, replacement, _probeSceneField);
        if (replaced != 1)
            _log?.LogWarning("[SceneLoadOpt] Built-in scene probe skip disabled: scene coroutine call site not matched.");
    }

    /// <summary>Runs in place of <c>BundlesManager.LoadBundleAsync</c> inside the scene coroutine; fails closed to the native call.</summary>
    private static IOperation<AssetBundle> LoadBundleProbe(BundlesManager manager, string bundleName, bool logErrors, string sceneName)
    {
        if (LoadingScope.IsMapLoading && CanSkipNow(manager, bundleName, sceneName))
            return new SkippedProbe();
        return manager.LoadBundleAsync(bundleName, logErrors);
    }

    private static bool CanSkipNow(BundlesManager manager, string bundle, string scene)
    {
        try
        {
            return RuntimeGate.IsMainThread
                && RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, Settings.SkipRedundantLoadingWork)
                && CanSkip(manager, bundle, scene);
        }
        catch (Exception ex)
        {
            // Access/IO errors and any surprise fall back to the native request; one warning is enough.
            if (Interlocked.Exchange(ref _probeErrorLogged, 1) == 0)
                _log?.LogWarning($"[SceneLoadOpt] Scene probe skip check failed, using the native request: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Fail-closed ladder: skip only when the scene is an exact built-in scene path, the bundle source is the
    /// game's own Windows bundle folder, and no manifest entry, SPT-registered bundle, loaded bundle, pending
    /// operation or file exists for that name.
    /// </summary>
    private static bool CanSkip(BundlesManager manager, string bundle, string scene)
    {
        if (string.IsNullOrEmpty(bundle) || !bundle.EndsWith(".unity", StringComparison.Ordinal)
            || bundle.IndexOfAny(AmbiguousUriCharacters) >= 0 || !string.Equals(bundle, scene, StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsBuiltInScene(scene))
            return false;

        string? url = manager.DownloadingUrl;
        if (url == null || !url.EndsWith("/", StringComparison.Ordinal)
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || !uri.IsFile || uri.IsUnc || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !string.Equals(Path.GetFullPath(uri.LocalPath).TrimEnd('/', '\\'), _expectedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Inspect the live dictionaries instead of caching a snapshot. Keys are compared ignoring case: the game's bundle
        // names are not consistently cased, and a missed match would skip the probe for a bundle that does exist.
        object? manifest = _manifestProperty!.GetValue(manager);
        if (manifest == null || _manifestDetails!.GetValue(manifest) is not IDictionary details || ContainsIgnoreCase(details, bundle))
            return false;
        if (_registeredBundles!.GetValue(null) is not IDictionary registered || ContainsIgnoreCase(registered, bundle))
            return false;
        if (manager._bundles == null || manager._loadBundleOperations == null
            || ContainsIgnoreCase(manager._bundles, bundle) || ContainsIgnoreCase(manager._loadBundleOperations, bundle))
        {
            return false;
        }

        string target = Path.GetFullPath(Path.Combine(uri.LocalPath, bundle));
        if (!target.StartsWith(_expectedDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            File.GetAttributes(target);
            return false;
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }

        return true;
    }

    private static bool ContainsIgnoreCase(IDictionary dictionary, string key)
    {
        if (dictionary.Contains(key))
            return true;

        foreach (object? existing in dictionary.Keys)
        {
            if (existing is string text && string.Equals(text, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsBuiltInScene(string path)
    {
        int index = SceneUtility.GetBuildIndexByScenePath(path);
        return index >= 0 && string.Equals(SceneUtility.GetScenePathByBuildIndex(index), path, StringComparison.Ordinal);
    }

    /// <summary>
    /// A failed, never-successful bundle operation. The scene coroutine awaits completion and ignores the
    /// result; a fabricated loaded bundle is never produced or cached.
    /// </summary>
    private sealed class SkippedProbe : Operation<AssetBundle>
    {
        public SkippedProbe()
        {
            Error = "EngineFixes skipped redundant built-in scene bundle probe";
        }
    }

}
