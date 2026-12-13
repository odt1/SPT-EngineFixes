using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx.Logging;
using Diz.Jobs;
using Diz.Resources;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Eliminates two synchronous-work yield stalls during cold boot and bundle loading under
/// <see cref="Settings.SkipRedundantLoadingWork"/>:
/// <list type="number">
/// <item><description><b>EasyBundle SameNameAsset scan</b>: after <c>LoadAllAssetsAsync()</c> finishes,
/// <c>EasyBundle.LoadingCoroutine</c> loops through <c>Assets[i].name == _keyWithoutExtension</c> and awaits
/// <c>JobScheduler.Yield()</c> on every single element. For multi-asset bundles without a matching name
/// (such as <c>shaders</c>), any frame over <c>JobScheduler.FrameTicks</c> traps the scheduler in its
/// <c>SlowFrames</c> path (1 asset check per 4 frames). Replacing only that post-<c>get_allAssets</c> yield
/// with a completed <see cref="IJobAwaitable"/> lets the existing loop finish in memory (&lt; 0.1 ms) while
/// keeping both async I/O polling yields and <c>_shouldBeLoaded</c> cancellation intact.</description></item>
/// <item><description><b>ShadersFinder dictionary warmup</b>: <c>ShadersFinder.InitShadersDictionary()</c>
/// calls <c>await Task.Yield()</c> after every one of its ~105 <c>Shader.Find</c> lookups (105 forced frames
/// during cold boot). Populating the dictionary in one pass removes those frame waits while setting the exact
/// same entries and <c>_isInited</c> flag.</description></item>
/// </list>
/// Both parts are live-switchable via <see cref="Settings.SkipRedundantLoadingWork"/> and
/// <see cref="Settings.DisableAllFixes"/>, and work on Solo SPT, FIKA, and FIKA Headless.
/// </summary>
internal static class BundleLoadOpt
{
    /// <summary>
    /// Immutable, allocation-free, thread-safe <see cref="IJobAwaitable"/> / <see cref="IJobAwaiter"/>
    /// that reports <see cref="IsCompleted"/> = <see langword="true"/> so the async state machine stays
    /// inline without suspending or touching <see cref="JobScheduler"/>'s shared mutable awaitable.
    /// </summary>
    private sealed class CompletedJobAwaitable : IJobAwaitable, IJobAwaiter
    {
        public static readonly CompletedJobAwaitable Instance = new();

        public IJobAwaiter GetAwaiter() => this;

        public bool IsCompleted => true;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => continuation?.Invoke();
    }

    private static ManualLogSource? _log;
    private static bool _initialized;

    private static volatile bool _bundleYieldMatched;
    private static bool _bundleYieldPatched;
    private static bool _shadersPatched;
    private static volatile bool _on;

    private static FieldInfo? _shadersDictField;
    private static FieldInfo? _shadersInitedField;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _initialized = true;
        _log = log;
        _bundleYieldMatched = false;
        _bundleYieldPatched = false;
        _shadersPatched = false;
        _shadersDictField = null;
        _shadersInitedField = null;

        _bundleYieldPatched = TryInstall(nameof(InstallBundleScanFastPath), InstallBundleScanFastPath, harmony) && _bundleYieldMatched;
        _shadersPatched = TryInstall(nameof(InstallShadersDictionaryFastPath), InstallShadersDictionaryFastPath, harmony);

        Apply();

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[BundleLoadOpt] Installed easyBundleScan={_bundleYieldPatched}, shadersDict={_shadersPatched}.");
        }
    }

    public static void Apply()
    {
        if (!_initialized)
            return;

        _on = RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, Settings.SkipRedundantLoadingWork);
    }

    public static void Shutdown()
    {
        _on = false;
        _bundleYieldMatched = false;
        _bundleYieldPatched = false;
        _shadersPatched = false;
        _shadersDictField = null;
        _shadersInitedField = null;
        _initialized = false;
    }

    private static bool TryInstall(string what, Action<Harmony> install, Harmony harmony)
    {
        try
        {
            install(harmony);
            return true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[BundleLoadOpt] {what} unavailable, vanilla behavior kept: {ex.Message}");
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // EasyBundle.LoadingCoroutine post-allAssets SameNameAsset loop
    // -------------------------------------------------------------------------

    private static void InstallBundleScanFastPath(Harmony harmony)
    {
        MethodInfo loadingCoroutine = AccessTools.Method(typeof(EasyBundle), nameof(EasyBundle.LoadingCoroutine), Type.EmptyTypes)
            ?? throw new MissingMethodException("EasyBundle.LoadingCoroutine()");
        if (loadingCoroutine.ReturnType != typeof(Task))
            throw new MissingMethodException("Task EasyBundle.LoadingCoroutine()");

        Type stateMachine = loadingCoroutine.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
            ?? throw new MissingMethodException("EasyBundle.LoadingCoroutine state machine");
        MethodInfo moveNext = AccessTools.DeclaredMethod(stateMachine, "MoveNext")
            ?? throw new MissingMethodException(stateMachine.FullName, "MoveNext");
        if (moveNext.IsStatic || moveNext.ReturnType != typeof(void) || moveNext.GetParameters().Length != 0)
            throw new MissingMethodException("EasyBundle.LoadingCoroutine MoveNext shape changed");

        ManipulatorInstaller.Patch(harmony, moveNext, typeof(BundleLoadOpt), nameof(BundleLoadingManipulator), () => _bundleYieldMatched);
    }

    private static void BundleLoadingManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(
            typeof(BundleLoadOpt),
            nameof(YieldSameNameAssetLoop),
            new[] { typeof(EJobPriority), typeof(JobYield) })!;

        _bundleYieldMatched = BotAudioIlPatcher.ReplaceSingleCallAfterAnchor(
            il,
            anchorDeclaringType: typeof(AssetBundleRequest).FullName!,
            anchorMethodName: "get_allAssets",
            targetDeclaringType: typeof(JobScheduler).FullName!,
            targetMethodName: nameof(JobScheduler.Yield),
            targetParamCount: 2,
            expectedTargetsBeforeAnchor: 2,
            replacement: replacement) == 1;

        if (!_bundleYieldMatched)
            _log?.LogWarning("[BundleLoadOpt] EasyBundle.LoadingCoroutine IL shape did not match expected 2-before / 1-after get_allAssets JobScheduler.Yield calls.");
    }

    private static IJobAwaitable YieldSameNameAssetLoop(EJobPriority priority, JobYield? jobYield)
    {
        if (_on)
            return CompletedJobAwaitable.Instance;

        return JobScheduler.Yield(priority, jobYield);
    }

    // -------------------------------------------------------------------------
    // ShadersFinder.InitShadersDictionary
    // -------------------------------------------------------------------------

    private static void InstallShadersDictionaryFastPath(Harmony harmony)
    {
        MethodInfo init = AccessTools.DeclaredMethod(typeof(ShadersFinder), nameof(ShadersFinder.InitShadersDictionary), Type.EmptyTypes)
            ?? throw new MissingMethodException("ShadersFinder.InitShadersDictionary()");
        if (!init.IsStatic || init.ReturnType != typeof(Task))
            throw new MissingMethodException("static Task ShadersFinder.InitShadersDictionary()");

        FieldInfo shadersField = AccessTools.Field(typeof(ShadersFinder), nameof(ShadersFinder.SHADERS))
            ?? throw new MissingMethodException("ShadersFinder.SHADERS");
        if (!shadersField.IsStatic || shadersField.FieldType != typeof(Dictionary<string, Shader>))
            throw new MissingMethodException("ShadersFinder.SHADERS type mismatch");

        FieldInfo initedField = AccessTools.Field(typeof(ShadersFinder), nameof(ShadersFinder._isInited))
            ?? throw new MissingMethodException("ShadersFinder._isInited");
        if (!initedField.IsStatic || initedField.FieldType != typeof(bool))
            throw new MissingMethodException("ShadersFinder._isInited type mismatch");

        _shadersDictField = shadersField;
        _shadersInitedField = initedField;

        harmony.Patch(
            init,
            prefix: new HarmonyMethod(typeof(BundleLoadOpt), nameof(InitShadersDictionaryPrefix)) { priority = Priority.Last });
    }

    private static bool InitShadersDictionaryPrefix(bool __runOriginal, ref Task __result)
    {
        if (!__runOriginal)
            return false;
        if (!_on || !_shadersPatched || !RuntimeGate.IsMainThread)
            return true;

        try
        {
            if (_shadersDictField?.GetValue(null) is not Dictionary<string, Shader> dict)
                return true;

            var keys = new string[dict.Count];
            dict.Keys.CopyTo(keys, 0);
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                dict[key] = Shader.Find(key);
            }

            _shadersInitedField!.SetValue(null, true);
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            _on = false;
            RuntimeGate.Fail(Settings.SkipRedundantLoadingWork, ex, nameof(InitShadersDictionaryPrefix));
            return true;
        }
    }
}
