using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Logging;
using EngineFixes.Core;
using HarmonyLib;
using Mono.Cecil;

namespace EngineFixes.Preloader;

/// <summary>
/// Zero-IL BepInEx 5 preloader patcher (<c>BepInEx/patchers/ODT-EngineFixes.Preloader.dll</c>).
/// Runs before Chainloader loads any plugins so verified Mono/reflection startup fixes apply across
/// the entire plugin startup phase:
///   1. <c>FastMonoTypeHash</c>: replaces <c>domain-&gt;memory_manager-&gt;type_hash-&gt;hash_func</c>
///      in-place with a collision-free hash and rehashes under Mono's own lock order.
///   2. <c>GC_dirty_inner</c> read-before-CAS fast path (25-byte pure inline patch).
///   3. <c>AccessTools.TypeByName</c> assembly-generation-invalidated cache installed in <c>Finish()</c>
///      right before Chainloader runs, then adopted and live-toggled by <c>ODT-EngineFixes.dll</c>.
///
/// Loads <c>BepInEx/plugins/ODT-EngineFixes/EngineFixesNative.dll</c> by explicit full path so
/// Preloader and Plugin share one module handle and native state. Silently no-ops if the plugin
/// folder was removed or the user disabled these settings in <c>com.odt.enginefixes.cfg</c>.
/// </summary>
public static class EarlyMonoPreloader
{
    public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

    private const long GcDirtyRva = 0x4E5490;

    // mono-2.0-bdwgc!GC_dirty_inner+0x20 (RVA 0x4E5490, 25B; verified in tools/asm/gc_dirty_check.sh)
    private static readonly byte[] GcDirtyOriginal =
    {
        0x41, 0x0F, 0x0D, 0x0C, 0xD1, 0x49, 0x8B, 0x04, 0xD1, 0x48, 0x8B, 0xC8, 0x4C, 0x0F, 0xAB, 0xC1,
        0xF0, 0x49, 0x0F, 0xB1, 0x0C, 0xD1, 0x75, 0xED, 0xC3,
    };

    private static readonly byte[] GcDirtyPatched =
    {
        0x49, 0x8B, 0x04, 0xD1, 0x48, 0x89, 0xC1, 0x4C, 0x0F, 0xAB, 0xC1, 0x72, 0x08, 0xF0, 0x49, 0x0F,
        0xB1, 0x0C, 0xD1, 0x75, 0xEF, 0xC3, 0x90, 0x90, 0x90,
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("EngineFixesNative.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashInit(IntPtr monoBase);

    [DllImport("EngineFixesNative.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashSetEnabled(
        int enabled,
        out uint outInUse,
        out uint outTableSize,
        out uint outMaxChainBefore,
        out uint outMaxChainAfter);

    [DllImport("EngineFixesNative.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EngineFixesMonoTypeHashLastError();

    [DllImport("EngineFixesNative.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int EngineFixesPatchBytesSafe(void* target, byte* bytes, UIntPtr len);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MonoGcToggleDelegate();

    private const string PreloaderHarmonyId = "com.odt.enginefixes.preloader";

    private static bool _ran;
    private static bool _finished;
    private static bool _readyForFinish;
    private static volatile bool _appliedGcDirty;
    private static EarlyPatchConfig _config;

    private static readonly object _typeCacheLock = new();
    private static Harmony? _typeCacheHarmony;
    private static TypeByNameCacheCore? _typeCache;
    private static Action<HarmonyLib.Tools.Logger.LogChannel, Func<string>, bool>? _harmonyLog;
    private static volatile bool _typeCacheInstalled;
    private static volatile bool _typeCacheEnabled;

    [ThreadStatic]
    private static bool _inTypeByName;

    public static bool AppliedGcDirty => _appliedGcDirty;

    public static void MarkGcDirtyReverted() => _appliedGcDirty = false;

    public static bool IsTypeByNameCacheInstalled => _typeCacheInstalled;

    public static bool IsTypeByNameCacheEnabled => _typeCacheInstalled && _typeCacheEnabled;

    public static void SetTypeByNameCacheEnabled(bool enabled)
    {
        if (!_typeCacheInstalled)
            return;

        _typeCacheEnabled = enabled;
        if (!enabled)
            _typeCache?.Invalidate();
    }

    public static void ShutdownTypeByNameCache()
    {
        lock (_typeCacheLock)
        {
            _typeCacheEnabled = false;
            _typeCacheInstalled = false;
            try
            {
                _typeCacheHarmony?.UnpatchSelf();
            }
            catch
            {
                // Best-effort unpatch during teardown.
            }
            _typeCacheHarmony = null;
            _typeCache?.Dispose();
            _typeCache = null;
        }
    }

    public static void Patch(AssemblyDefinition assembly)
    {
        // Zero IL modifications.
    }

    public static void Initialize()
    {
        if (_ran)
            return;
        _ran = true;

        try
        {
            string pluginDir = Path.Combine(Paths.PluginPath, "ODT-EngineFixes");
            string dllPath = Path.Combine(pluginDir, "EngineFixesNative.dll");
            string managedPath = Path.Combine(pluginDir, "ODT-EngineFixes.dll");
            if (!File.Exists(dllPath) || !File.Exists(managedPath))
            {
                // Silently no-op if the user removed, moved, or disabled ODT-EngineFixes in plugins/.
                return;
            }

            string cfgPath = Path.Combine(Paths.ConfigPath, "com.odt.enginefixes.cfg");
            EarlyPatchConfig cfg = PreloaderConfig.LoadFromFile(cfgPath);
            _config = cfg;
            if (!cfg.AnyEnabled)
                return;

            IntPtr monoBase = GetModuleHandleW("mono-2.0-bdwgc.dll");
            if (monoBase == IntPtr.Zero
                || !BuildVerifier.TryReadInMemoryRsds(monoBase, out string? pdbId, out uint imgSize, out uint stamp)
                || !string.Equals(pdbId, BuildVerifier.ExpectedMonoBdwgcPdbId, StringComparison.OrdinalIgnoreCase)
                || imgSize != BuildVerifier.ExpectedMonoBdwgcImageSize
                || stamp != BuildVerifier.ExpectedMonoBdwgcTimeDateStamp)
            {
                LogWarning($"Skipping early Mono patches: mono-2.0-bdwgc.dll build mismatch (base=0x{monoBase.ToInt64():X}).");
                return;
            }

            if (LoadLibraryW(dllPath) == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                LogWarning($"Failed to load EngineFixesNative.dll (Win32={err}): {dllPath}");
                return;
            }

            _readyForFinish = true;

            string typeHashStatus = "SKIP";
            if (cfg.WantMonoTypeHash)
            {
                if (EngineFixesMonoTypeHashInit(monoBase) != 0
                    && EngineFixesMonoTypeHashSetEnabled(1, out uint inUse, out uint tableSize, out uint maxBefore, out uint maxAfter) != 0)
                {
                    typeHashStatus = $"ON (inUse={inUse}, buckets={tableSize}, maxChain {maxBefore}->{maxAfter})";
                }
                else
                {
                    IntPtr errPtr = EngineFixesMonoTypeHashLastError();
                    string reason = errPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(errPtr) ?? "unknown") : "unknown";
                    typeHashStatus = $"FAIL ({reason})";
                }
            }

            string gcDirtyStatus = "SKIP";
            if (cfg.WantGcDirtyFastPath)
            {
                gcDirtyStatus = ApplyGcDirtyFastPath(monoBase);
                if (string.Equals(gcDirtyStatus, "ON", StringComparison.Ordinal))
                    _appliedGcDirty = true;
            }

            LogInfo($"Early Mono patches ready: type_hash={typeHashStatus}, gc_dirty={gcDirtyStatus}");
        }
        catch (Exception ex)
        {
            _readyForFinish = false;
            LogWarning($"Early Mono preloader skipped due to error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static void Finish()
    {
        if (_finished)
            return;
        _finished = true;

        if (!_readyForFinish || !_config.WantMonoTypeHash)
            return;

        try
        {
            InstallTypeByNameCacheInternal();
        }
        catch (Exception ex)
        {
            LogWarning($"Early AccessTools.TypeByName cache skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallTypeByNameCacheInternal()
    {
        lock (_typeCacheLock)
        {
            if (_typeCacheInstalled)
                return;

            MethodInfo? target = typeof(AccessTools).GetMethod(
                nameof(AccessTools.TypeByName),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);
            if (target == null || target.ReturnType != typeof(Type))
            {
                LogWarning("Early AccessTools.TypeByName cache skipped: AccessTools.TypeByName(string) signature not found.");
                return;
            }

            _harmonyLog = ResolveHarmonyLogger();
            var cache = new TypeByNameCacheCore(onFirstMiss: LogHarmonyTypeMiss);
            var harmony = new Harmony(PreloaderHarmonyId);

            // Keep _typeCacheEnabled false while Patch() itself runs, then flip ON once patched.
            _typeCacheEnabled = false;
            _typeCache = cache;
            _typeCacheHarmony = harmony;

            try
            {
                MethodInfo prefix = typeof(EarlyMonoPreloader).GetMethod(
                    nameof(TypeByNamePrefix),
                    BindingFlags.NonPublic | BindingFlags.Static)!;
                harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
            }
            catch
            {
                _typeCacheEnabled = false;
                _typeCacheInstalled = false;
                _typeCacheHarmony = null;
                _typeCache = null;
                cache.Dispose();
                throw;
            }

            _typeCacheInstalled = true;
            _typeCacheEnabled = true;
            LogInfo("Early AccessTools.TypeByName cache ready.");
        }
    }

    private static bool TypeByNamePrefix(bool __runOriginal, string name, ref Type? __result)
    {
        if (!__runOriginal || !_typeCacheEnabled || string.IsNullOrEmpty(name) || _inTypeByName)
            return true;

        TypeByNameCacheCore? cache = _typeCache;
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

    private static unsafe string ApplyGcDirtyFastPath(IntPtr monoBase)
    {
        IntPtr target = new IntPtr(monoBase.ToInt64() + GcDirtyRva);
        if (BytesMatch(target, GcDirtyPatched))
            return "ALREADY_ON";
        if (!BytesMatch(target, GcDirtyOriginal))
            return "MISMATCH";

        MonoGcToggleDelegate? gcDisable = null;
        MonoGcToggleDelegate? gcEnable = null;
        IntPtr pDisable = GetProcAddress(monoBase, "mono_unity_gc_disable");
        IntPtr pEnable = GetProcAddress(monoBase, "mono_unity_gc_enable");
        if (pDisable != IntPtr.Zero && pEnable != IntPtr.Zero)
        {
            gcDisable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pDisable);
            gcEnable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pEnable);
        }

        bool gcPaused = false;
        if (gcDisable != null && gcEnable != null)
        {
            gcDisable();
            gcPaused = true;
        }

        try
        {
            fixed (byte* p = GcDirtyPatched)
            {
                return EngineFixesPatchBytesSafe(target.ToPointer(), p, (UIntPtr)GcDirtyPatched.Length) != 0
                    ? "ON"
                    : "FAIL";
            }
        }
        finally
        {
            if (gcPaused)
                gcEnable!();
        }
    }

    private static unsafe bool BytesMatch(IntPtr address, byte[] expected)
    {
        byte* p = (byte*)address.ToPointer();
        for (int i = 0; i < expected.Length; i++)
        {
            if (p[i] != expected[i])
                return false;
        }
        return true;
    }

    private static void LogInfo(string message)
    {
        try
        {
            ManualLogSource log = Logger.CreateLogSource("ODT-EngineFixes.Preloader");
            log.LogInfo(message);
            Logger.Sources.Remove(log);
        }
        catch
        {
            // Ignore logging errors during early bootstrap.
        }
    }

    private static void LogWarning(string message)
    {
        try
        {
            ManualLogSource log = Logger.CreateLogSource("ODT-EngineFixes.Preloader");
            log.LogWarning(message);
            Logger.Sources.Remove(log);
        }
        catch
        {
            // Ignore logging errors during early bootstrap.
        }
    }
}
