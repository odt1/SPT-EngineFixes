using System;
using System.Reflection;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;

namespace EngineFixes.Systems;

/// <summary>
/// Manages the assembly-generation-invalidated <c>HarmonyLib.AccessTools.TypeByName(string)</c> cache.
/// When <c>ODT-EngineFixes.Preloader.dll</c> installed the hook before Chainloader, this class adopts
/// and live-toggles it via reflection (zero hard compile-time dependency on the optional preloader).
/// When the preloader is absent, this class installs the identical Harmony prefix directly so F12
/// toggles, <c>DisableAllFixes</c>, and <c>OnDestroy</c> teardown behave identically either way.
/// </summary>
internal static class TypeByNameCacheOpt
{
    private const string PreloaderAssemblyName = "ODT-EngineFixes.Preloader";
    private const string PreloaderTypeName = "EngineFixes.Preloader.EarlyMonoPreloader";

    private static bool _initialized;
    private static bool _adoptedFromPreloader;
    private static bool _localInstalled;
    private static int _loggedState = -1;

    private static Action<bool>? _preloaderSetEnabled;
    private static Action? _preloaderShutdown;

    private static TypeByNameCacheCore? _localCache;
    private static Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>? _harmonyLog;
    private static volatile bool _localEnabled;

    [ThreadStatic]
    private static bool _inTypeByName;

    public static bool IsAvailable => _adoptedFromPreloader || _localInstalled;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _initialized = true;
        _adoptedFromPreloader = false;
        _localInstalled = false;
        _loggedState = -1;
        _preloaderSetEnabled = null;
        _preloaderShutdown = null;

        if (TryBindPreloader(out _preloaderSetEnabled, out _preloaderShutdown))
        {
            _adoptedFromPreloader = true;
            return;
        }

        try
        {
            MethodInfo? target = typeof(AccessTools).GetMethod(
                nameof(AccessTools.TypeByName),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);
            if (target == null || target.ReturnType != typeof(Type))
            {
                log.LogWarning("[TypeByNameCacheOpt] AccessTools.TypeByName(string) not found; keeping vanilla lookup.");
                return;
            }

            _harmonyLog = ResolveHarmonyLogger();
            _localCache = new TypeByNameCacheCore(onFirstMiss: LogHarmonyTypeMiss);
            _localEnabled = false;

            MethodInfo prefix = typeof(TypeByNameCacheOpt).GetMethod(
                nameof(TypeByNamePrefix),
                BindingFlags.NonPublic | BindingFlags.Static)!;
            harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
            _localInstalled = true;
        }
        catch (Exception ex)
        {
            _localEnabled = false;
            _localInstalled = false;
            _localCache?.Dispose();
            _localCache = null;
            log.LogWarning($"[TypeByNameCacheOpt] Could not install AccessTools.TypeByName cache: {ex.Message}");
        }
    }

    public static void Apply(ManualLogSource log)
    {
        if (!_initialized || (!_adoptedFromPreloader && !_localInstalled))
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastMonoTypeHash);

        if (_adoptedFromPreloader)
        {
            try
            {
                _preloaderSetEnabled?.Invoke(want);
            }
            catch (Exception ex)
            {
                log.LogWarning($"[TypeByNameCacheOpt] Failed toggling preloader TypeByName cache ({want}): {ex.Message}");
                return;
            }
        }
        else
        {
            _localEnabled = want;
            if (!want)
                _localCache?.Invalidate();
        }

        int nextState = want ? 1 : 0;
        if (nextState != _loggedState)
        {
            bool firstAdoption = _loggedState < 0 && _adoptedFromPreloader && want;
            _loggedState = nextState;
            if (Settings.DetailedPatchLogging.Value || firstAdoption)
            {
                string origin = firstAdoption ? " (adopted from preloader)" : string.Empty;
                log.LogInfo($"[TypeByNameCacheOpt] AccessTools.TypeByName cache: {(want ? "ON" : "OFF")}{origin}");
            }
        }
    }

    public static void Shutdown(ManualLogSource log)
    {
        if (!_initialized)
        {
            RevertPreloaderCacheIfLoaded(log);
            return;
        }

        if (_adoptedFromPreloader)
        {
            try
            {
                _preloaderShutdown?.Invoke();
            }
            catch (Exception ex)
            {
                log.LogWarning($"[TypeByNameCacheOpt] Preloader cache shutdown error: {ex.Message}");
            }
        }

        _localEnabled = false;
        _localInstalled = false;
        _adoptedFromPreloader = false;
        _preloaderSetEnabled = null;
        _preloaderShutdown = null;
        _localCache?.Dispose();
        _localCache = null;
        _loggedState = -1;
        _initialized = false;
    }

    /// <summary>
    /// Cleanly disables and unpatches the preloader's <c>AccessTools.TypeByName</c> hook if loaded,
    /// used on conflict-abort or partial-init recovery before <see cref="Init"/> ran.
    /// </summary>
    public static void RevertPreloaderCacheIfLoaded(ManualLogSource log)
    {
        try
        {
            int reverted = 0;
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                if (TryBindPreloaderAssembly(assemblies[i], out _, out Action? shutdown))
                {
                    shutdown?.Invoke();
                    reverted++;
                }
            }
            if (reverted > 0)
                log.LogInfo($"[TypeByNameCacheOpt] Reverted early preloader AccessTools.TypeByName cache ({reverted}).");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[TypeByNameCacheOpt] Failed reverting preloader TypeByName cache: {ex.Message}");
        }
    }

    private static bool TryBindPreloader(out Action<bool>? setEnabled, out Action? shutdown)
    {
        setEnabled = null;
        shutdown = null;
        try
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                if (TryBindPreloaderAssembly(assemblies[i], out setEnabled, out shutdown))
                    return true;
            }
        }
        catch
        {
            setEnabled = null;
            shutdown = null;
        }
        return false;
    }

    private static bool TryBindPreloaderAssembly(Assembly? a, out Action<bool>? setEnabled, out Action? shutdown)
    {
        setEnabled = null;
        shutdown = null;
        if (a == null || a.IsDynamic)
            return false;

        string? name;
        try
        {
            name = a.GetName().Name;
        }
        catch
        {
            return false;
        }
        if (!string.Equals(name, PreloaderAssemblyName, StringComparison.Ordinal))
            return false;

        Type? preloaderType = a.GetType(PreloaderTypeName, throwOnError: false);
        if (preloaderType == null)
            return false;

        PropertyInfo? installedProp = preloaderType.GetProperty("IsTypeByNameCacheInstalled", BindingFlags.Public | BindingFlags.Static);
        if (installedProp == null || installedProp.GetValue(null) is not bool installed || !installed)
            return false;

        MethodInfo? setMethod = preloaderType.GetMethod("SetTypeByNameCacheEnabled", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
        MethodInfo? shutdownMethod = preloaderType.GetMethod("ShutdownTypeByNameCache", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        if (setMethod == null || shutdownMethod == null)
            return false;

        setEnabled = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), setMethod);
        shutdown = (Action)Delegate.CreateDelegate(typeof(Action), shutdownMethod);
        return true;
    }

    private static bool TypeByNamePrefix(bool __runOriginal, string name, ref Type? __result)
    {
        if (!__runOriginal || !_localEnabled || string.IsNullOrEmpty(name) || _inTypeByName)
            return true;

        TypeByNameCacheCore? cache = _localCache;
        if (cache == null)
            return true;

        _inTypeByName = true;
        try
        {
            __result = cache.Resolve(name);
            return false;
        }
        catch
        {
            return true;
        }
        finally
        {
            _inTypeByName = false;
        }
    }

    private static Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>? ResolveHarmonyLogger()
    {
        try
        {
            MethodInfo? logMethod = typeof(HarmonyLib.Tools.Logger).GetMethod(
                "Log",
                BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(HarmonyLib.Tools.Logger.LogChannel), typeof(Func<string>), typeof(bool) },
                null);
            if (logMethod != null)
            {
                return (Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>)Delegate.CreateDelegate(
                    typeof(Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>),
                    logMethod);
            }
        }
        catch
        {
            // Logging fallback is optional.
        }
        return null;
    }

    private static void LogHarmonyTypeMiss(string name)
    {
        Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>? log = _harmonyLog;
        if (log != null)
            log(HarmonyLib.Tools.Logger.LogChannel.Warn, () => "AccessTools.TypeByName: Could not find type named " + name, false);
    }
}
