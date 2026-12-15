using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using EngineFixes.Core.JitPrewarm;
using UnityEngine;

namespace EngineFixes.Core;

internal static class NativeBridge
{
    private const string DllName = "EngineFixesNative.dll";

    public const uint CpuFeatureAvx2 = 1u << 0;
    public const uint CpuFeatureSse41 = 1u << 1;
    public const uint CpuFeaturePopcnt = 1u << 2;
    public const uint CpuFeatureInvariantTsc = 1u << 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MonoGcToggleDelegate();

    private static ManualLogSource? _log;
    private static IntPtr _moduleHandle;
    private static MonoGcToggleDelegate? _monoGcDisable;
    private static MonoGcToggleDelegate? _monoGcEnable;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePatchOp
    {
        public IntPtr Target;
        public IntPtr Bytes;
        public UIntPtr Length;
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int EngineFixesPatchBytesSafe(void* target, byte* bytes, UIntPtr len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int EngineFixesPatchBytesBatchSafe(NativePatchOp* ops, UIntPtr opCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint EngineFixesCpuFeatures();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong EngineFixesCalibrateTscPerUs();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesClassifyLodCells(
        int cellCount,
        float* centers,
        float* radii,
        float* planes,
        float eyeX, float eyeY, float eyeZ,
        float showMargin, float hideMargin, float hideShare, float keepDist,
        float* outNear,
        byte* outFlags);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesClassifyOpticCells(
        int cellCount,
        float* centers,
        float* radii,
        float* planes,
        float eyeX, float eyeY, float eyeZ,
        float scopeMargin, float shadowKeepDist,
        float* outNear,
        byte* outFlags);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesQueryVramInfoForAdapter(
        uint targetVendorId,
        uint targetDeviceId,
        out ulong localUsageBytes,
        out ulong localBudgetBytes,
        out ulong nonlocalUsageBytes,
        out ulong nonlocalBudgetBytes,
        out ulong dedicatedVramBytes);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesJitRecordSize();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EngineFixesJitLastError();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesJitInstall();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitUninstall();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitMarkMainThread();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitSetRecording(int enabled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitStopRecordingForFlush();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitSetPhase(int phase);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitSetThreadSuppressed(int suppressed);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesJitDrain([In, Out] JitRecord[] outBuf, int capacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesJitDiscardPending();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EngineFixesJitMethodDeclaringType(IntPtr method);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong EngineFixesJitDroppedCount();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashInit(IntPtr monoBase);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashIsEnabled();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashSetEnabled(
        int enabled,
        out uint outInUse,
        out uint outTableSize,
        out uint outMaxChainBefore,
        out uint outMaxChainAfter);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EngineFixesMonoTypeHashLastError();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void EngineFixesBotKernelsInit(IntPtr unityBase);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FtjSetIntDelegate(int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FtjVoidDelegate();

    private static volatile bool _vramQueryUnsupported;
    private static volatile bool _batchPatchUnsupported;
    private static uint _cachedGpuVendorId;
    private static uint _cachedGpuDeviceId;
    private static bool _gpuIdsResolved;

    public static bool Available { get; private set; }
    public static bool IsWine { get; private set; }
    public static uint CpuFeatures { get; private set; }
    public static bool HasAvx2 => (CpuFeatures & CpuFeatureAvx2) != 0;
    public static bool HasSse41 => (CpuFeatures & CpuFeatureSse41) != 0;
    public static bool HasPopcnt => (CpuFeatures & CpuFeaturePopcnt) != 0;
    public static bool HasInvariantTsc => (CpuFeatures & CpuFeatureInvariantTsc) != 0;

    public static void Init(ManualLogSource log)
    {
        _log = log;
        _moduleHandle = IntPtr.Zero;
        Available = false;
        IsWine = DetectWineRuntime();
        CpuFeatures = 0;
        _monoGcDisable = null;
        _monoGcEnable = null;
        _vramQueryUnsupported = false;
        _gpuIdsResolved = false;
        _cachedGpuVendorId = 0u;
        _cachedGpuDeviceId = 0u;

        try
        {
            ResolveMonoGcGuards();

            string? pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (string.IsNullOrEmpty(pluginDir))
            {
                log.LogError($"[NativeBridge] Could not determine plugin directory for {DllName}; native bridge disabled.");
                return;
            }

            string fullPath = Path.Combine(pluginDir, DllName);
            if (!File.Exists(fullPath))
            {
                log.LogError($"[NativeBridge] Expected native DLL not found at '{fullPath}'; native bridge disabled.");
                return;
            }

            IntPtr h = LoadLibraryW(fullPath);
            if (h == IntPtr.Zero)
            {
                log.LogError($"[NativeBridge] LoadLibraryW failed for '{fullPath}' (Win32 error {Marshal.GetLastWin32Error()}).");
                return;
            }

            _moduleHandle = h;
            CpuFeatures = EngineFixesCpuFeatures();
            Available = true;
            string wineSuffix = IsWine ? " Wine=True" : string.Empty;
            log.LogInfo($"[NativeBridge] Loaded {DllName}: AVX2={HasAvx2} SSE4.1={HasSse41} POPCNT={HasPopcnt}{wineSuffix}");
        }
        catch (Exception ex)
        {
            _moduleHandle = IntPtr.Zero;
            Available = false;
            CpuFeatures = 0;
            log.LogError($"[NativeBridge] Failed to initialize {DllName}: {ex.Message}");
        }
    }

    public static IntPtr GetModuleHandle(string moduleName)
    {
        return string.IsNullOrEmpty(moduleName) ? IntPtr.Zero : GetModuleHandleW(moduleName);
    }

    /// <summary>
    /// Resolves a native export address from EngineFixesNative.dll via GetProcAddress so
    /// native code-cave trampolines can call SIMD kernels directly with zero managed transitions.
    /// </summary>
    public static IntPtr GetExportAddress(string exportName)
    {
        if (!Available || _moduleHandle == IntPtr.Zero || string.IsNullOrEmpty(exportName))
            return IntPtr.Zero;

        return GetProcAddress(_moduleHandle, exportName);
    }

    public static IntPtr GetCombineMipBatchesAddress(out bool isAvx2)
    {
        isAvx2 = HasAvx2;
        if (isAvx2)
        {
            IntPtr avx2 = GetExportAddress("EngineFixesCombineMipBatchesAvx2");
            if (avx2 != IntPtr.Zero)
                return avx2;
            isAvx2 = false;
        }
        return GetExportAddress("EngineFixesCombineMipBatchesSse2");
    }

    public static IntPtr GetLodLoopV3Address(out bool isAvx2)
    {
        // Compiled EngineFixesLodLoopV3Avx2 uses POPCNT (GCC target("avx2") emits popcnt).
        isAvx2 = HasAvx2 && HasPopcnt;
        if (isAvx2)
        {
            IntPtr avx2 = GetExportAddress("EngineFixesLodLoopV3Avx2");
            if (avx2 != IntPtr.Zero)
                return avx2;
            isAvx2 = false;
        }
        return GetExportAddress("EngineFixesLodLoopV3Sse2");
    }

    public static IntPtr GetUpdateStreamingRenderersAddress()
    {
        return GetExportAddress("EngineFixesUpdateStreamingRenderers");
    }

    public static bool TryInitBotKernels(IntPtr unityBase)
    {
        if (!Available || unityBase == IntPtr.Zero)
            return false;
        try
        {
            EngineFixesBotKernelsInit(unityBase);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            _log?.LogWarning($"[NativeBridge] EngineFixesBotKernelsInit export missing in {DllName}; native bot kernels unavailable.");
            return false;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[NativeBridge] EngineFixesBotKernelsInit failed: {ex.Message}");
            return false;
        }
    }

    public static IntPtr GetPlayableTraverseAddress()
    {
        return GetExportAddress("EngineFixesPlayableTraverse");
    }

    public static IntPtr GetPreProcessAnimationAddress()
    {
        return GetExportAddress("EngineFixesPreProcessAnimation");
    }

    public static IntPtr GetPhysxShapeChangeAddress()
    {
        return GetExportAddress("EngineFixesShapeSimOnVolumeOrTransformChange");
    }

    public static IntPtr GetAnimatorFireBehavioursAddress()
    {
        return GetExportAddress("EngineFixesAnimatorFireBehaviours");
    }

    public static IntPtr GetActiveChildCountAddress(out bool isAvx2)
    {
        isAvx2 = HasAvx2;
        if (isAvx2)
        {
            IntPtr avx2 = GetExportAddress("EngineFixesGetActiveChildCountAvx2");
            if (avx2 != IntPtr.Zero)
                return avx2;
            isAvx2 = false;
        }
        return GetExportAddress("EngineFixesGetActiveChildCountSse2");
    }

    public static ulong CalibrateTscPerUs()
    {
        if (!Available || !HasInvariantTsc)
            return 0UL;
        try
        {
            return EngineFixesCalibrateTscPerUs();
        }
        catch
        {
            return 0UL;
        }
    }

    private static bool DetectWineRuntime()
    {
        try
        {
            IntPtr ntdll = GetModuleHandleW("ntdll.dll");
            return ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static void ResolveMonoGcGuards()
    {
        // Unity's Mono Boehm GC (mono-2.0-bdwgc.dll) uses preemptive SuspendThread in GC_stop_world.
        // Bracketing EngineFixesPatchBytesSafe with mono_unity_gc_disable/enable (nested GC_dont_gc
        // counter protected by GC_allocate_ml) drains any in-flight GC stop-the-world and prevents
        // a background Mono thread from suspending our thread while we suspend sibling threads.
        IntPtr mono = GetModuleHandleW("mono-2.0-bdwgc.dll");
        if (mono == IntPtr.Zero)
            return;

        IntPtr pDisable = GetProcAddress(mono, "mono_unity_gc_disable");
        IntPtr pEnable = GetProcAddress(mono, "mono_unity_gc_enable");
        if (pDisable != IntPtr.Zero && pEnable != IntPtr.Zero)
        {
            _monoGcDisable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pDisable);
            _monoGcEnable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pEnable);
        }
    }

    public static unsafe bool PatchBytesSafe(IntPtr target, byte[] bytes)
    {
        if (!Available || target == IntPtr.Zero || bytes == null || bytes.Length == 0)
            return false;

        if (!RuntimeGate.IsMainThread)
        {
            _log?.LogError($"[NativeBridge] PatchBytesSafe refused off main thread (target=0x{target.ToInt64():X}).");
            return false;
        }

        MonoGcToggleDelegate? gcDisable = _monoGcDisable;
        MonoGcToggleDelegate? gcEnable = _monoGcEnable;
        bool gcPaused = false;
        if (gcDisable != null && gcEnable != null)
        {
            gcDisable();
            gcPaused = true;
        }

        try
        {
            fixed (byte* p = bytes)
            {
                return EngineFixesPatchBytesSafe(target.ToPointer(), p, (UIntPtr)bytes.Length) != 0;
            }
        }
        finally
        {
            if (gcPaused)
                gcEnable!();
        }
    }

    public static unsafe bool PatchBytesBatchSafe(System.Collections.Generic.IReadOnlyList<(IntPtr Target, byte[] Bytes)> ops)
    {
        if (!Available || _batchPatchUnsupported || ops == null || ops.Count == 0)
            return false;

        if (!RuntimeGate.IsMainThread)
        {
            _log?.LogError($"[NativeBridge] PatchBytesBatchSafe refused off main thread (count={ops.Count}).");
            return false;
        }

        int count = ops.Count;
        for (int i = 0; i < count; i++)
        {
            if (ops[i].Target == IntPtr.Zero || ops[i].Bytes == null || ops[i].Bytes.Length == 0)
                return false;
        }

        GCHandle[] pins = new GCHandle[count];
        NativePatchOp[] nativeOps = new NativePatchOp[count];
        int pinnedCount = 0;
        bool gcPaused = false;
        MonoGcToggleDelegate? gcDisable = _monoGcDisable;
        MonoGcToggleDelegate? gcEnable = _monoGcEnable;

        try
        {
            for (int i = 0; i < count; i++)
            {
                byte[] buf = ops[i].Bytes;
                GCHandle handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
                pins[pinnedCount++] = handle;
                nativeOps[i] = new NativePatchOp
                {
                    Target = ops[i].Target,
                    Bytes = handle.AddrOfPinnedObject(),
                    Length = (UIntPtr)buf.Length,
                };
            }

            if (gcDisable != null && gcEnable != null)
            {
                gcDisable();
                gcPaused = true;
            }

            fixed (NativePatchOp* pOps = nativeOps)
            {
                return EngineFixesPatchBytesBatchSafe(pOps, (UIntPtr)count) != 0;
            }
        }
        catch (EntryPointNotFoundException)
        {
            _batchPatchUnsupported = true;
            _log?.LogWarning($"[NativeBridge] EngineFixesPatchBytesBatchSafe export missing in {DllName}; falling back to per-site patching.");
            return false;
        }
        finally
        {
            if (gcPaused)
                gcEnable!();

            for (int i = 0; i < pinnedCount; i++)
            {
                if (pins[i].IsAllocated)
                    pins[i].Free();
            }
        }
    }

    public static unsafe bool TryClassifyLodCells(
        int cellCount,
        float[] centers,
        float[] radii,
        float[] planes,
        float eyeX, float eyeY, float eyeZ,
        float showMargin, float hideMargin, float hideShare, float keepDist,
        float[] outNear,
        byte[] outFlags)
    {
        if (!Available || cellCount <= 0
            || centers == null || radii == null || planes == null || outNear == null || outFlags == null
            || (long)centers.Length < (long)cellCount * 3L || radii.Length < cellCount || planes.Length < 16
            || outNear.Length < cellCount || outFlags.Length < cellCount)
            return false;

        fixed (float* pCenters = centers)
        fixed (float* pRadii = radii)
        fixed (float* pPlanes = planes)
        fixed (float* pNear = outNear)
        fixed (byte* pFlags = outFlags)
        {
            EngineFixesClassifyLodCells(
                cellCount, pCenters, pRadii, pPlanes,
                eyeX, eyeY, eyeZ,
                showMargin, hideMargin, hideShare, keepDist,
                pNear, pFlags);
        }
        return true;
    }

    public static unsafe bool TryClassifyOpticCells(
        int cellCount,
        float[] centers,
        float[] radii,
        float[] planes,
        float eyeX, float eyeY, float eyeZ,
        float scopeMargin, float shadowKeepDist,
        float[] outNear,
        byte[] outFlags)
    {
        if (!Available || cellCount <= 0
            || centers == null || radii == null || planes == null || outNear == null || outFlags == null
            || (long)centers.Length < (long)cellCount * 3L || radii.Length < cellCount || planes.Length < 16
            || outNear.Length < cellCount || outFlags.Length < cellCount)
            return false;

        fixed (float* pCenters = centers)
        fixed (float* pRadii = radii)
        fixed (float* pPlanes = planes)
        fixed (float* pNear = outNear)
        fixed (byte* pFlags = outFlags)
        {
            EngineFixesClassifyOpticCells(
                cellCount, pCenters, pRadii, pPlanes,
                eyeX, eyeY, eyeZ,
                scopeMargin, shadowKeepDist,
                pNear, pFlags);
        }
        return true;
    }

    public static bool TryQueryVramInfo(
        out float localUsageMb,
        out float localBudgetMb,
        out float nonlocalUsageMb,
        out float dedicatedVramMb)
    {
        return TryQueryVramInfo(
            out localUsageMb,
            out localBudgetMb,
            out nonlocalUsageMb,
            out _,
            out dedicatedVramMb);
    }

    public static bool TryQueryVramInfo(
        out float localUsageMb,
        out float localBudgetMb,
        out float nonlocalUsageMb,
        out float nonlocalBudgetMb,
        out float dedicatedVramMb)
    {
        localUsageMb = 0f;
        localBudgetMb = 0f;
        nonlocalUsageMb = 0f;
        nonlocalBudgetMb = 0f;
        dedicatedVramMb = 0f;

        if (!Available || _vramQueryUnsupported)
            return false;

        if (!_gpuIdsResolved)
        {
            _gpuIdsResolved = true;
            try
            {
                int vid = SystemInfo.graphicsDeviceVendorID;
                int did = SystemInfo.graphicsDeviceID;
                _cachedGpuVendorId = vid > 0 ? (uint)vid : 0u;
                _cachedGpuDeviceId = did > 0 ? (uint)did : 0u;
            }
            catch
            {
                _cachedGpuVendorId = 0u;
                _cachedGpuDeviceId = 0u;
            }
        }

        try
        {
            if (EngineFixesQueryVramInfoForAdapter(
                _cachedGpuVendorId,
                _cachedGpuDeviceId,
                out ulong localUsage,
                out ulong localBudget,
                out ulong nonlocalUsage,
                out ulong nonlocalBudget,
                out ulong dedicatedVram) == 0)
            {
                return false;
            }

            const float invMb = 1f / 1048576f;
            localUsageMb = localUsage * invMb;
            localBudgetMb = localBudget * invMb;
            nonlocalUsageMb = nonlocalUsage * invMb;
            nonlocalBudgetMb = nonlocalBudget * invMb;
            dedicatedVramMb = dedicatedVram * invMb;
            return localBudget > 0UL;
        }
        catch (EntryPointNotFoundException)
        {
            _vramQueryUnsupported = true;
            _log?.LogWarning("[NativeBridge] EngineFixesQueryVramInfoForAdapter export missing in EngineFixesNative.dll; disabling DXGI VRAM queries.");
            return false;
        }
        catch (DllNotFoundException)
        {
            _vramQueryUnsupported = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryJitInstall(out string error)
    {
        error = string.Empty;
        if (!Available)
        {
            error = $"{DllName} is not loaded.";
            return false;
        }

        try
        {
            int expectedSize = Marshal.SizeOf<JitRecord>();
            int nativeSize = EngineFixesJitRecordSize();
            if (nativeSize != expectedSize)
            {
                error = $"JitRecord ABI size mismatch (native={nativeSize}, managed={expectedSize}).";
                return false;
            }

            if (EngineFixesJitInstall() == 0)
            {
                IntPtr msgPtr = EngineFixesJitLastError();
                error = msgPtr != IntPtr.Zero
                    ? (Marshal.PtrToStringUTF8(msgPtr) ?? "EngineFixesJitInstall failed.")
                    : "EngineFixesJitInstall failed.";
                return false;
            }

            EngineFixesJitMarkMainThread();
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"JIT profiler export missing in {DllName}: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static void JitUninstall()
    {
        if (!Available)
            return;
        try
        {
            EngineFixesJitUninstall();
        }
        catch
        {
            // Ignore during teardown.
        }
    }

    public static void JitSetRecording(bool enabled)
    {
        if (!Available)
            return;
        EngineFixesJitSetRecording(enabled ? 1 : 0);
    }

    public static void JitStopRecordingForFlush()
    {
        if (!Available)
            return;
        EngineFixesJitStopRecordingForFlush();
    }

    public static void JitSetPhase(bool inRaid)
    {
        if (!Available)
            return;
        EngineFixesJitSetPhase(inRaid ? 1 : 0);
    }

    public static void JitSetThreadSuppressed(bool suppressed)
    {
        if (!Available)
            return;
        EngineFixesJitSetThreadSuppressed(suppressed ? 1 : 0);
    }

    public static int JitDrain(JitRecord[] buffer, int capacity)
    {
        if (!Available || buffer == null || capacity <= 0)
            return 0;
        int cap = Math.Min(capacity, buffer.Length);
        return EngineFixesJitDrain(buffer, cap);
    }

    public static void JitDiscardPending()
    {
        if (!Available)
            return;
        EngineFixesJitDiscardPending();
    }

    public static IntPtr JitMethodDeclaringType(IntPtr method)
    {
        if (!Available || method == IntPtr.Zero)
            return IntPtr.Zero;
        return EngineFixesJitMethodDeclaringType(method);
    }

    public static ulong JitDroppedCount()
    {
        if (!Available)
            return 0UL;
        try
        {
            return EngineFixesJitDroppedCount();
        }
        catch
        {
            return 0UL;
        }
    }

    public static bool TryMonoTypeHashInit(IntPtr monoBase, out string error)
    {
        error = string.Empty;
        if (!Available || monoBase == IntPtr.Zero)
        {
            error = !Available ? $"{DllName} is not loaded." : "mono-2.0-bdwgc.dll base is zero.";
            return false;
        }

        try
        {
            if (EngineFixesMonoTypeHashInit(monoBase) != 0)
                return true;

            IntPtr msgPtr = EngineFixesMonoTypeHashLastError();
            error = msgPtr != IntPtr.Zero
                ? (Marshal.PtrToStringUTF8(msgPtr) ?? "EngineFixesMonoTypeHashInit failed.")
                : "EngineFixesMonoTypeHashInit failed.";
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"MonoTypeHash export missing in {DllName}: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static bool MonoTypeHashIsEnabled()
    {
        if (!Available)
            return false;
        try
        {
            return EngineFixesMonoTypeHashIsEnabled() != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryMonoTypeHashSetEnabled(
        bool enabled,
        out uint inUse,
        out uint tableSize,
        out uint maxChainBefore,
        out uint maxChainAfter,
        out string error)
    {
        inUse = 0u;
        tableSize = 0u;
        maxChainBefore = 0u;
        maxChainAfter = 0u;
        error = string.Empty;

        if (!Available)
        {
            error = $"{DllName} is not loaded.";
            return false;
        }
        if (!RuntimeGate.IsMainThread)
        {
            error = "EngineFixesMonoTypeHashSetEnabled must be called on the main thread.";
            return false;
        }

        try
        {
            if (EngineFixesMonoTypeHashSetEnabled(
                enabled ? 1 : 0,
                out inUse,
                out tableSize,
                out maxChainBefore,
                out maxChainAfter) != 0)
            {
                return true;
            }

            IntPtr msgPtr = EngineFixesMonoTypeHashLastError();
            error = msgPtr != IntPtr.Zero
                ? (Marshal.PtrToStringUTF8(msgPtr) ?? "EngineFixesMonoTypeHashSetEnabled failed.")
                : "EngineFixesMonoTypeHashSetEnabled failed.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Best-effort cleanup of any early Mono patches applied by ODT-EngineFixes.Preloader.dll
    /// when Plugin.Awake() aborts early (e.g. Smoothie conflict) before NativeBridge.Init().
    /// </summary>
    public static unsafe bool TryRevertEarlyPreloaderPatches(
        IntPtr monoBase,
        bool revertGcDirty,
        long gcDirtyRva,
        byte[] gcDirtyOriginal,
        byte[] gcDirtyPatched,
        out bool revertedTypeHash,
        out bool revertedGcDirty)
    {
        revertedTypeHash = false;
        revertedGcDirty = false;

        try
        {
            IntPtr nativeMod = GetModuleHandleW(DllName);
            if (nativeMod == IntPtr.Zero)
                return false;

            try
            {
                if (EngineFixesMonoTypeHashIsEnabled() != 0)
                {
                    if (EngineFixesMonoTypeHashSetEnabled(0, out _, out _, out _, out _) != 0)
                        revertedTypeHash = true;
                }
            }
            catch
            {
                // Ignore if export missing or not initialized.
            }

            if (revertGcDirty && monoBase != IntPtr.Zero)
            {
                IntPtr target = new IntPtr(monoBase.ToInt64() + gcDirtyRva);
                if (NativePatchEngine.VerifyBytes(target, gcDirtyPatched))
                {
                    MonoGcToggleDelegate? gcDisable = null;
                    MonoGcToggleDelegate? gcEnable = null;
                    IntPtr pDisable = GetProcAddress(monoBase, "mono_unity_gc_disable");
                    IntPtr pEnable = GetProcAddress(monoBase, "mono_unity_gc_enable");
                    if (pDisable != IntPtr.Zero && pEnable != IntPtr.Zero)
                    {
                        gcDisable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pDisable);
                        gcEnable = Marshal.GetDelegateForFunctionPointer<MonoGcToggleDelegate>(pEnable);
                    }

                    bool paused = false;
                    if (gcDisable != null && gcEnable != null)
                    {
                        gcDisable();
                        paused = true;
                    }
                    try
                    {
                        fixed (byte* pOrig = gcDirtyOriginal)
                        {
                            revertedGcDirty = EngineFixesPatchBytesSafe(target.ToPointer(), pOrig, (UIntPtr)gcDirtyOriginal.Length) != 0;
                        }
                    }
                    finally
                    {
                        if (paused)
                            gcEnable!();
                    }
                }
            }

            return revertedTypeHash || revertedGcDirty;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort silencing of standalone <c>FuckThisJIT.Native.dll</c> if it was already loaded
    /// during standalone plugin <c>Awake()</c> prior to auto-ejection.
    /// </summary>
    public static bool TrySilenceLegacyFtjNative()
    {
        try
        {
            IntPtr mod = GetModuleHandleW("FuckThisJIT.Native.dll");
            if (mod == IntPtr.Zero)
                return false;

            IntPtr pSetRec = GetProcAddress(mod, "ftj_set_recording");
            if (pSetRec != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<FtjSetIntDelegate>(pSetRec)(0);

            IntPtr pStopTelem = GetProcAddress(mod, "ftj_telemetry_stop");
            if (pStopTelem != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<FtjVoidDelegate>(pStopTelem)();

            return true;
        }
        catch
        {
            return false;
        }
    }
}
