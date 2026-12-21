using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Replaces per-AreaLight Camera.onPreCull subscriptions and ~25-50 individual unculled CommandBuffers
/// with one central Camera.onPreCull handler writing frustum-culled AreaLights into a single batched
/// CommandBuffer per camera at CameraEvent.AfterImageEffectsOpaque (immediately after AreaLightManager's
/// ClearStencil For AreaLight). Preserves AreaLight.Init (FumsCustoms), FIKA Host/Peer/Spectator,
/// live A/B toggling, and stays completely dormant on FIKA Headless.
/// </summary>
internal static class AreaLightBatchOpt
{
    private const CameraEvent AreaLightEvent = CameraEvent.AfterImageEffectsOpaque;
    private const float BoundsEpsilon = 0.05f;

    private const uint KwNegative = 1u << 0;
    private const uint KwAmbient = 1u << 1;
    private const uint KwSpotlight = 1u << 2;
    private const uint KwSpecular = 1u << 3;
    private const uint KwShadowCubePlanes = 1u << 4;
    private const uint KwInvertedShadowCubePlanes = 1u << 5;
    private const uint FlagDrawShadowRenderer = 1u << 6;
    private const uint FlagShadowRendererInverted = 1u << 7;
    private const int PassShift = 8;

    private struct Frustum6
    {
        public float Nx0, Ny0, Nz0, D0, Ax0, Ay0, Az0;
        public float Nx1, Ny1, Nz1, D1, Ax1, Ay1, Az1;
        public float Nx2, Ny2, Nz2, D2, Ax2, Ay2, Az2;
        public float Nx3, Ny3, Nz3, D3, Ax3, Ay3, Az3;
        public float Nx4, Ny4, Nz4, D4, Ax4, Ay4, Az4;
        public float Nx5, Ny5, Nz5, D5, Ax5, Ay5, Az5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Frustum6 FromPlanes(Plane[] planes)
        {
            Frustum6 f = default;
            Vector3 n = planes[0].normal;
            f.Nx0 = n.x; f.Ny0 = n.y; f.Nz0 = n.z; f.D0 = planes[0].distance;
            f.Ax0 = Math.Abs(n.x); f.Ay0 = Math.Abs(n.y); f.Az0 = Math.Abs(n.z);

            n = planes[1].normal;
            f.Nx1 = n.x; f.Ny1 = n.y; f.Nz1 = n.z; f.D1 = planes[1].distance;
            f.Ax1 = Math.Abs(n.x); f.Ay1 = Math.Abs(n.y); f.Az1 = Math.Abs(n.z);

            n = planes[2].normal;
            f.Nx2 = n.x; f.Ny2 = n.y; f.Nz2 = n.z; f.D2 = planes[2].distance;
            f.Ax2 = Math.Abs(n.x); f.Ay2 = Math.Abs(n.y); f.Az2 = Math.Abs(n.z);

            n = planes[3].normal;
            f.Nx3 = n.x; f.Ny3 = n.y; f.Nz3 = n.z; f.D3 = planes[3].distance;
            f.Ax3 = Math.Abs(n.x); f.Ay3 = Math.Abs(n.y); f.Az3 = Math.Abs(n.z);

            n = planes[4].normal;
            f.Nx4 = n.x; f.Ny4 = n.y; f.Nz4 = n.z; f.D4 = planes[4].distance;
            f.Ax4 = Math.Abs(n.x); f.Ay4 = Math.Abs(n.y); f.Az4 = Math.Abs(n.z);

            n = planes[5].normal;
            f.Nx5 = n.x; f.Ny5 = n.y; f.Nz5 = n.z; f.D5 = planes[5].distance;
            f.Ax5 = Math.Abs(n.x); f.Ay5 = Math.Abs(n.y); f.Az5 = Math.Abs(n.z);
            return f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IntersectsAabb(float cx, float cy, float cz, float ex, float ey, float ez)
        {
            if (Nx0 * cx + Ny0 * cy + Nz0 * cz + D0 + (Ax0 * ex + Ay0 * ey + Az0 * ez) < 0f) return false;
            if (Nx1 * cx + Ny1 * cy + Nz1 * cz + D1 + (Ax1 * ex + Ay1 * ey + Az1 * ez) < 0f) return false;
            if (Nx2 * cx + Ny2 * cy + Nz2 * cz + D2 + (Ax2 * ex + Ay2 * ey + Az2 * ez) < 0f) return false;
            if (Nx3 * cx + Ny3 * cy + Nz3 * cz + D3 + (Ax3 * ex + Ay3 * ey + Az3 * ez) < 0f) return false;
            if (Nx4 * cx + Ny4 * cy + Nz4 * cz + D4 + (Ax4 * ex + Ay4 * ey + Az4 * ez) < 0f) return false;
            if (Nx5 * cx + Ny5 * cy + Nz5 * cz + D5 + (Ax5 * ex + Ay5 * ey + Az5 * ez) < 0f) return false;
            return true;
        }
    }

    private struct LightEntry
    {
        public AreaLight Light;
        public int InstanceId;
        public ulong OrderSeq;
        public bool DetachedFromPreCull;
        public bool DisabledSourceRenderer;
        public bool BoundsValid;
        public Mesh? CachedCube;
        public Material? LastLutMaterial;
        public Matrix4x4 CachedMatrix;
        public float Cx, Cy, Cz;
        public float Ex, Ey, Ez;
    }

    private struct LightRenderSnapshot
    {
        public int InstanceId;
        public uint FlagsAndPass;
        public float Intensity;
        public Color Color;
        public float SpecularScale;
        public float Hardness;
        public float AtanFov;
        public Vector3 LightPos;
        public Vector3 LightDir;
        public Matrix4x4 M0;
        public Matrix4x4 M1;
        public Matrix4x4 M2;
        public Matrix4x4 M3;
        public Mesh? Cube;
        public Material? ProxyMaterial;
        public float ShadowFeather;
        public float InvertedShadowFeather;
        public Vector4[]? ShadowCubePlanesRef;
        public Vector4[]? InvertedShadowCubePlanesRef;
        public ulong ShadowPlanesHash;
        public ulong InvertedShadowPlanesHash;
        public MeshRenderer? ShadowRendererToDraw;
        public Material? ShadowRendererMaterial;
    }

    private sealed class CameraBatchState
    {
        public readonly WeakReference<Camera> CameraRef;
        public CommandBuffer? Buffer;
        public bool Attached;
        public bool DepthModeSet;
        public bool HasCachedRecord;
        public bool CachedIsOptic;
        public bool CachedIsGamma;
        public bool CachedHasTrailingClearStencil;
        public int CachedCount;
        public LightRenderSnapshot[] CachedSnapshots = Array.Empty<LightRenderSnapshot>();
        public Material? ClearStencilMat;
        public Mesh? ClearStencilQuad;
        public bool OwnsClearStencilAssets;

        public CameraBatchState(Camera cam)
        {
            CameraRef = new WeakReference<Camera>(cam);
            Buffer = new CommandBuffer { name = "AreaLights (Batched)" };
        }

        public void InvalidateCache()
        {
            HasCachedRecord = false;
            CachedHasTrailingClearStencil = false;
            if (CachedCount > 0 && CachedSnapshots.Length > 0)
            {
                Array.Clear(CachedSnapshots, 0, Math.Min(CachedCount, CachedSnapshots.Length));
            }
            CachedCount = 0;
        }

        public void EnsureSnapshotCapacity(int count)
        {
            if (CachedSnapshots.Length < count)
            {
                Array.Resize(ref CachedSnapshots, Math.Max(16, Math.Max(count, CachedSnapshots.Length * 2)));
            }
        }

        public void ReleaseClearStencilAssets()
        {
            if (OwnsClearStencilAssets)
            {
                Material? mat = ClearStencilMat;
                if (IsUnityAlive(mat))
                    UnityEngine.Object.Destroy(mat);

                Mesh? quad = ClearStencilQuad;
                if (IsUnityAlive(quad))
                    UnityEngine.Object.Destroy(quad);
            }

            ClearStencilMat = null;
            ClearStencilQuad = null;
            OwnsClearStencilAssets = false;
        }

        public void Dispose(bool removeFromCamera)
        {
            InvalidateCache();
            ReleaseClearStencilAssets();
            CommandBuffer? buf = Buffer;
            Buffer = null;
            if (buf != null)
            {
                if (removeFromCamera && Attached && CameraRef.TryGetTarget(out Camera? cam) && IsUnityAlive(cam))
                {
                    cam!.RemoveCommandBuffer(AreaLightEvent, buf);
                }
                Attached = false;
                buf.Dispose();
            }
            else
            {
                Attached = false;
            }
        }
    }

    internal static long LightsDrawn;
    internal static long LightsCulled;
    internal static long CameraBatchesRun;
    internal static long BatchesCacheHit;
    internal static long BatchesRebuilt;
    internal static long TrailingStencilRestores;

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static readonly AccessTools.FieldRef<CommandBuffer, IntPtr>? CmdBufPtrRef = BindCmdBufPtr();
    private static readonly AccessTools.FieldRef<AreaLightManager, Material?>? AreaLightManagerClearMatRef = BindAreaLightManagerField<Material?>("_clearStencilMat");
    private static readonly AccessTools.FieldRef<AreaLightManager, Mesh?>? AreaLightManagerQuadMeshRef = BindAreaLightManagerField<Mesh?>("_quadMesh");
    private static readonly Plane[] ScratchPlanes = new Plane[6];
    private static readonly Dictionary<int, int> IndexById = new(64);
    private static readonly Dictionary<int, CameraBatchState> CameraBatches = new(4);
    private static readonly List<int> DeadCameraIds = new(4);

    private static LightEntry[] _entries = Array.Empty<LightEntry>();
    private static int[] _visibleIndices = Array.Empty<int>();
    private static AreaLightBatchPolicy.VisibleLightItem[] _visibleNormal = Array.Empty<AreaLightBatchPolicy.VisibleLightItem>();
    private static AreaLightBatchPolicy.VisibleLightItem[] _visibleShadowRenderer = Array.Empty<AreaLightBatchPolicy.VisibleLightItem>();
    private static int _entryCount;
    private static ulong _nextOrderSeq;
    private static bool _orderScrambled;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _active;
    private static bool _preCullSubscribed;
    private static bool _inPreCull;
    private static int _pruneCounter;

    // Shader property IDs matching AreaLight.SetShaderIDs() and AreaLightManager.Awake()
    private static int _idLightPos;
    private static int _idLightDir;
    private static int _idLightColor;
    private static int _idSpecularScale;
    private static int _idHardness;
    private static int _idAtanFov;
    private static int _idLightAsQuad;
    private static int _idLightVerts;
    private static int _idShadowProjectionMatrix;
    private static int _idClipCube;
    private static int _idShadowPlaneFeather;
    private static int _idShadowPlanes;
    private static int _idInvertedShadowPlaneFeather;
    private static int _idInvertedShadowPlanes;
    private static int _idStencilValue;

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? BindCachedPtr()
    {
        try
        {
            return AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
        }
        catch
        {
            return null;
        }
    }

    private static AccessTools.FieldRef<CommandBuffer, IntPtr>? BindCmdBufPtr()
    {
        try
        {
            return AccessTools.FieldRefAccess<CommandBuffer, IntPtr>("m_Ptr");
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IntPtr GetCmdBufPtr(CommandBuffer? buf)
    {
        if (buf == null || CmdBufPtrRef == null)
            return IntPtr.Zero;
        return CmdBufPtrRef(buf);
    }

    private static AccessTools.FieldRef<AreaLightManager, T>? BindAreaLightManagerField<T>(string fieldName)
    {
        try
        {
            return AccessTools.FieldRefAccess<AreaLightManager, T>(fieldName);
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null)
            return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldBeActive()
    {
        return _initialized
            && !RuntimeGate.IsHeadless
            && RuntimeGate.GateOptimizeLightSystems;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;

        try
        {
            MethodInfo? mOnEnable = AccessTools.Method(typeof(AreaLight), nameof(AreaLight.OnEnable), Type.EmptyTypes);
            MethodInfo? mOnDisable = AccessTools.Method(typeof(AreaLight), nameof(AreaLight.OnDisable), Type.EmptyTypes);
            MethodInfo? mOnDestroy = AccessTools.Method(typeof(AreaLight), nameof(AreaLight.OnDestroy), Type.EmptyTypes);
            MethodInfo? mPreCull = AccessTools.Method(typeof(AreaLight), nameof(AreaLight.PreCull), new[] { typeof(Camera) });

            if (mOnEnable == null || mOnDisable == null || mOnDestroy == null || mPreCull == null)
            {
                log.LogWarning("[AreaLightBatchOpt] AreaLight target methods missing; batching skipped.");
                return;
            }

            _idLightPos = Shader.PropertyToID("_LightPos");
            _idLightDir = Shader.PropertyToID("_LightDir");
            _idLightColor = Shader.PropertyToID("_LightColor");
            _idSpecularScale = Shader.PropertyToID("_SpecularScale");
            _idHardness = Shader.PropertyToID("_Hardness");
            _idAtanFov = Shader.PropertyToID("_AtanFov");
            _idLightAsQuad = Shader.PropertyToID("_LightAsQuad");
            _idLightVerts = Shader.PropertyToID("_LightVerts");
            _idShadowProjectionMatrix = Shader.PropertyToID("_ShadowProjectionMatrix");
            _idClipCube = Shader.PropertyToID("_ClipCube");
            _idShadowPlaneFeather = Shader.PropertyToID("_ShadowPlaneFeather");
            _idShadowPlanes = Shader.PropertyToID("_ShadowPlanes");
            _idInvertedShadowPlaneFeather = Shader.PropertyToID("_InvertedShadowPlaneFeather");
            _idInvertedShadowPlanes = Shader.PropertyToID("_InvertedShadowPlanes");
            _idStencilValue = Shader.PropertyToID("_StencilValue");

            harmony.Patch(mOnEnable, postfix: new HarmonyMethod(typeof(AreaLightBatchOpt), nameof(AreaLightOnEnablePostfix)));
            harmony.Patch(mOnDisable, postfix: new HarmonyMethod(typeof(AreaLightBatchOpt), nameof(AreaLightOnDisableOrDestroyPostfix)));
            harmony.Patch(mOnDestroy, postfix: new HarmonyMethod(typeof(AreaLightBatchOpt), nameof(AreaLightOnDisableOrDestroyPostfix)));
            harmony.Patch(mPreCull, prefix: new HarmonyMethod(typeof(AreaLightBatchOpt), nameof(AreaLightPreCullPrefix)));

            _initialized = true;

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo("[AreaLightBatchOpt] Initialized central frustum-culled AreaLight CommandBuffer batching.");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[AreaLightBatchOpt] Initialization skipped: {ex.Message}");
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (ShouldBeActive())
        {
            Activate();
        }
        else
        {
            Deactivate(clearDeadLightsOnly: false);
        }
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        DisposeAllCameraBatches();
        RestoreDetachedLightsAndPruneDead();
        if (_preCullSubscribed)
        {
            Camera.onPreCull -= OnCameraPreCull;
            _preCullSubscribed = false;
        }
        _active = false;
    }

    public static void Shutdown()
    {
        if (_preCullSubscribed)
        {
            Camera.onPreCull -= OnCameraPreCull;
            _preCullSubscribed = false;
        }

        _active = false;
        DisposeAllCameraBatches();
        RestoreDetachedLightsAndPruneDead();

        if (_entryCount > 0 && _entries.Length > 0)
            Array.Clear(_entries, 0, Math.Min(_entryCount, _entries.Length));
        _entryCount = 0;
        _nextOrderSeq = 0;
        _orderScrambled = false;
        _visibleIndices = Array.Empty<int>();
        _visibleNormal = Array.Empty<AreaLightBatchPolicy.VisibleLightItem>();
        _visibleShadowRenderer = Array.Empty<AreaLightBatchPolicy.VisibleLightItem>();
        IndexById.Clear();

        _initialized = false;
        _log = null;
    }

    private static void Activate()
    {
        if (!_preCullSubscribed)
        {
            Camera.onPreCull += OnCameraPreCull;
            _preCullSubscribed = true;
        }

        _active = true;

        // Detach any already-active AreaLights (e.g. toggled ON mid-raid or enabled during map load).
        for (int i = _entryCount - 1; i >= 0; i--)
        {
            ref LightEntry entry = ref _entries[i];
            AreaLight light = entry.Light;
            if (!IsUnityAlive(light))
            {
                RemoveEntryAt(i);
                continue;
            }

            if (!entry.DetachedFromPreCull && light.bool_0)
            {
                DetachLightFromVanillaPreCull(ref entry);
            }
        }
    }

    private static void Deactivate(bool clearDeadLightsOnly)
    {
        _active = false;

        if (_preCullSubscribed)
        {
            Camera.onPreCull -= OnCameraPreCull;
            _preCullSubscribed = false;
        }

        DisposeAllCameraBatches();

        if (!clearDeadLightsOnly)
        {
            RestoreDetachedLightsAndPruneDead();
        }
    }

    private static void DisposeAllCameraBatches()
    {
        if (CameraBatches.Count == 0)
            return;

        foreach (KeyValuePair<int, CameraBatchState> pair in CameraBatches)
        {
            try
            {
                pair.Value.Dispose(removeFromCamera: true);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[AreaLightBatchOpt] Error disposing batched CommandBuffer: {ex.Message}");
            }
        }

        CameraBatches.Clear();
        DeadCameraIds.Clear();
    }

    private static void RestoreDetachedLightsAndPruneDead()
    {
        if (_entryCount == 0)
            return;

        // Compact surviving entries forward (preserving relative order) and drop dead Unity objects.
        int write = 0;
        for (int i = 0; i < _entryCount; i++)
        {
            AreaLight light = _entries[i].Light;
            if (!IsUnityAlive(light))
                continue;

            if (write != i)
                _entries[write] = _entries[i];
            write++;
        }

        if (write < _entryCount)
        {
            Array.Clear(_entries, write, _entryCount - write);
            _entryCount = write;
            IndexById.Clear();
            for (int i = 0; i < _entryCount; i++)
                IndexById[_entries[i].InstanceId] = i;
        }

        if (_entryCount <= 1)
            _orderScrambled = false;

        if (_entryCount == 0)
            return;

        EnsureVisibleScratchCapacity(_entryCount);
        int normalCount = 0;
        int shadowRendererCount = 0;
        for (int i = 0; i < _entryCount; i++)
        {
            ref LightEntry entry = ref _entries[i];
            AreaLight light = entry.Light;
            bool isShadowRenderer = AreaLightBatchPolicy.IsShadowRendererLight(
                light.bool_4,
                light.bool_3,
                IsUnityAlive(light.ShadowRendererToDraw),
                IsUnityAlive(light.ShadowRendererMaterial));
            var item = new AreaLightBatchPolicy.VisibleLightItem(i, entry.OrderSeq);
            if (isShadowRenderer)
                _visibleShadowRenderer[shadowRendererCount++] = item;
            else
                _visibleNormal[normalCount++] = item;
        }

        // Re-subscribe normal AreaLights first in ascending OrderSeq, then ShadowRendererToDraw
        // AreaLights last in ascending OrderSeq so live toggle-OFF never puts a full-screen
        // stencil-wiping light ahead of normal AreaLights.
        int restoreCount = AreaLightBatchPolicy.BuildRestoreOrder(
            _visibleNormal, normalCount, _visibleShadowRenderer, shadowRendererCount, _visibleIndices);

        for (int r = 0; r < restoreCount; r++)
        {
            ref LightEntry entry = ref _entries[_visibleIndices[r]];
            AreaLight light = entry.Light;

            if (entry.DisabledSourceRenderer)
            {
                entry.DisabledSourceRenderer = false;
                try
                {
                    if (light.m_Intensity > 0f && light.isActiveAndEnabled && IsUnityAlive(light.m_SourceRenderer))
                        light.m_SourceRenderer.enabled = true;
                }
                catch
                {
                    // Best-effort source renderer restore.
                }
            }

            if (entry.DetachedFromPreCull)
            {
                entry.DetachedFromPreCull = false;
                try
                {
                    if (light.isActiveAndEnabled && light.bool_0)
                    {
                        Camera.onPreCull = (Camera.CameraCallback)Delegate.Combine(
                            Camera.onPreCull,
                            new Camera.CameraCallback(light.PreCull));
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[AreaLightBatchOpt] Error restoring AreaLight PreCull: {ex.Message}");
                }
            }
        }
    }

    private static void DetachLightFromVanillaPreCull(ref LightEntry entry)
    {
        AreaLight light = entry.Light;
        Camera.onPreCull = (Camera.CameraCallback)Delegate.Remove(
            Camera.onPreCull,
            new Camera.CameraCallback(light.PreCull));
        light.Cleanup();
        entry.DetachedFromPreCull = true;
    }

    private static int RegisterLight(AreaLight light)
    {
        int id = light.GetInstanceID();
        if (IndexById.TryGetValue(id, out int existingIdx))
            return existingIdx;

        if (_entryCount >= _entries.Length)
        {
            Array.Resize(ref _entries, Math.Max(32, _entries.Length * 2));
        }

        int idx = _entryCount++;
        _entries[idx] = new LightEntry
        {
            Light = light,
            InstanceId = id,
            OrderSeq = ++_nextOrderSeq,
        };
        IndexById[id] = idx;
        return idx;
    }

    private static void UnregisterLight(AreaLight light)
    {
        int id = light.GetInstanceID();
        if (IndexById.TryGetValue(id, out int idx))
        {
            RemoveEntryAt(idx);
            InvalidateAllCameraCaches();
        }
    }

    private static void InvalidateAllCameraCaches()
    {
        if (CameraBatches.Count == 0)
            return;

        foreach (KeyValuePair<int, CameraBatchState> pair in CameraBatches)
        {
            pair.Value.InvalidateCache();
        }
    }

    private static void RemoveEntryAt(int idx)
    {
        int last = --_entryCount;
        int removedId = _entries[idx].InstanceId;
        IndexById.Remove(removedId);

        if (idx < last)
        {
            _entries[idx] = _entries[last];
            IndexById[_entries[idx].InstanceId] = idx;
            _orderScrambled = true;
        }
        else if (_entryCount <= 1)
        {
            _orderScrambled = false;
        }

        _entries[last] = default;
    }

    private static void EnsureVisibleScratchCapacity(int count)
    {
        if (_visibleIndices.Length < count)
        {
            int nextSize = Math.Max(32, Math.Max(count, _visibleIndices.Length * 2));
            Array.Resize(ref _visibleIndices, nextSize);
            Array.Resize(ref _visibleNormal, nextSize);
            Array.Resize(ref _visibleShadowRenderer, nextSize);
        }
    }

    private static void AreaLightOnEnablePostfix(AreaLight __instance)
    {
        if (!_initialized || !IsUnityAlive(__instance))
            return;

        try
        {
            // Vanilla AreaLight.OnEnable only subscribes Camera.onPreCull inside `if (Init())` (sets bool_0 = true).
            if (!__instance.bool_0)
                return;

            int idx = RegisterLight(__instance);
            if (_active && ShouldBeActive())
            {
                ref LightEntry entry = ref _entries[idx];
                if (!entry.DetachedFromPreCull)
                {
                    DetachLightFromVanillaPreCull(ref entry);
                }
            }
        }
        catch (Exception ex)
        {
            Deactivate(clearDeadLightsOnly: false);
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "AreaLightBatchOpt.OnEnable");
        }
    }

    private static void AreaLightOnDisableOrDestroyPostfix(AreaLight __instance)
    {
        if (!_initialized || ReferenceEquals(__instance, null))
            return;

        try
        {
            UnregisterLight(__instance);
        }
        catch
        {
            // Best-effort cleanup on disable/destroy.
        }
    }

    private static bool AreaLightPreCullPrefix(AreaLight __instance)
    {
        if (!_active || !ShouldBeActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (!__instance.bool_0)
                return true;

            int idx = RegisterLight(__instance);
            ref LightEntry entry = ref _entries[idx];
            if (!entry.DetachedFromPreCull)
            {
                DetachLightFromVanillaPreCull(ref entry);
            }

            return false;
        }
        catch (Exception ex)
        {
            Deactivate(clearDeadLightsOnly: false);
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "AreaLightBatchOpt.PreCull");
            return true;
        }
    }

    private static void OnCameraPreCull(Camera cam)
    {
        if (!_active || !ShouldBeActive())
        {
            if (_active)
                Deactivate(clearDeadLightsOnly: false);
            return;
        }

        if (!IsUnityAlive(cam) || _inPreCull)
            return;

        _inPreCull = true;
        try
        {
            // Match AreaLight.InsideShadowmapCameraRender()
            RenderTexture? targetRt = cam.targetTexture;
            if (targetRt != null && targetRt.format == RenderTextureFormat.Shadowmap)
                return;

            Camera? current = Camera.current;
            if (current != null && current.targetTexture != null
                && current.targetTexture.format == RenderTextureFormat.Shadowmap)
            {
                return;
            }

            bool isOptic = cam.CompareTag("OpticCamera");
            if (!isOptic && !cam.CompareTag("MainCamera"))
                return;

            int camId = cam.GetInstanceID();
            int count = _entryCount;
            if (count == 0)
            {
                ClearCameraBatchIfPresent(camId);
                return;
            }

            // Periodically prune dead cameras from weak-ref dictionary.
            if ((++_pruneCounter & 127) == 0 && CameraBatches.Count > 0)
                PruneDeadCameras();

            GeometryUtility.CalculateFrustumPlanes(cam, ScratchPlanes);
            Frustum6 frustum = Frustum6.FromPlanes(ScratchPlanes);
            bool isGamma = QualitySettings.activeColorSpace == ColorSpace.Gamma;

            EnsureVisibleScratchCapacity(count);

            CameraBatchState? batch = TryGetCameraBatch(cam, camId);
            bool cacheMatches = batch != null
                && batch.HasCachedRecord
                && batch.Attached
                && batch.CachedIsOptic == isOptic
                && batch.CachedIsGamma == isGamma;

            int normalCount = 0;
            int shadowRendererCount = 0;
            int culledCount = 0;

            // Pass 1A: pure-managed visibility culling + partition normal lights ahead of
            // ShadowRendererToDraw lights (whose AdvancedLightShadowMesh Pass 0 wipes screen
            // stencil 192 -> 128 without restoring it).
            for (int i = 0; i < count; i++)
            {
                ref LightEntry entry = ref _entries[i];
                AreaLight area = entry.Light;
                if (!IsUnityAlive(area))
                {
                    RemoveEntryAt(i);
                    i--;
                    count--;
                    continue;
                }

                float intensity = area.m_Intensity;
                if (intensity <= 0f)
                {
                    MeshRenderer? srcRend = area.m_SourceRenderer;
                    if (IsUnityAlive(srcRend))
                    {
                        bool disabledFlag = entry.DisabledSourceRenderer;
                        AreaLightBatchPolicy.SourceRendererAction act = AreaLightBatchPolicy.EvaluateSourceRenderer(
                            intensity, lightActiveAndEnabled: false, srcRend!.enabled, ref disabledFlag);
                        entry.DisabledSourceRenderer = disabledFlag;
                        if (act == AreaLightBatchPolicy.SourceRendererAction.Disable)
                            srcRend.enabled = false;
                    }
                    continue;
                }

                if (entry.DisabledSourceRenderer)
                {
                    MeshRenderer? srcRend = area.m_SourceRenderer;
                    bool srcAlive = IsUnityAlive(srcRend);
                    bool disabledFlag = entry.DisabledSourceRenderer;
                    AreaLightBatchPolicy.SourceRendererAction act = AreaLightBatchPolicy.EvaluateSourceRenderer(
                        intensity, area.isActiveAndEnabled, srcAlive && srcRend!.enabled, ref disabledFlag);
                    entry.DisabledSourceRenderer = disabledFlag;
                    if (act == AreaLightBatchPolicy.SourceRendererAction.Restore && srcAlive)
                        srcRend!.enabled = true;
                }

                Color color = area.m_Color;
                if (color.r == 0f && color.g == 0f && color.b == 0f)
                    continue;

                if (!area.bool_0 && !area.Init())
                    continue;

                if (!area.bool_4)
                    area.CalculateDefaultValues();

                Mesh? cube = area.m_Cube;
                Material? proxyMat = area.m_ProxyMaterial;
                if (!IsUnityAlive(cube) || !IsUnityAlive(proxyMat))
                    continue;

                if (!entry.BoundsValid
                    || !ReferenceEquals(entry.CachedCube, cube)
                    || !MatrixEquals(in entry.CachedMatrix, in area.matrix4x4_1))
                {
                    RefreshWorldBounds(ref entry, cube!, in area.matrix4x4_1);
                }

                if (!frustum.IntersectsAabb(entry.Cx, entry.Cy, entry.Cz, entry.Ex, entry.Ey, entry.Ez))
                {
                    culledCount++;
                    continue;
                }

                if (!ReferenceEquals(entry.LastLutMaterial, proxyMat))
                {
                    area.SetUpLUTs();
                    entry.LastLutMaterial = proxyMat;
                }

                bool isShadowRenderer = area.bool_3
                    && IsUnityAlive(area.ShadowRendererToDraw)
                    && IsUnityAlive(area.ShadowRendererMaterial);
                var item = new AreaLightBatchPolicy.VisibleLightItem(i, entry.OrderSeq);
                if (isShadowRenderer)
                    _visibleShadowRenderer[shadowRendererCount++] = item;
                else
                    _visibleNormal[normalCount++] = item;
            }

            int visibleCount = AreaLightBatchPolicy.FinalizeVisibleOrder(
                _visibleNormal, normalCount, _visibleShadowRenderer, shadowRendererCount, _orderScrambled, _visibleIndices);
            bool needTrailingClear = AreaLightBatchPolicy.NeedsTrailingStencilRestore(shadowRendererCount);

            // Pass 1B: exact steady-state cache comparison against final render order.
            if (visibleCount > 0 && cacheMatches)
            {
                if (visibleCount != batch!.CachedCount
                    || batch.CachedHasTrailingClearStencil != needTrailingClear
                    || (needTrailingClear && (!IsUnityAlive(batch.ClearStencilMat) || !IsUnityAlive(batch.ClearStencilQuad))))
                {
                    cacheMatches = false;
                }
                else
                {
                    for (int v = 0; v < visibleCount; v++)
                    {
                        ref LightEntry entry = ref _entries[_visibleIndices[v]];
                        AreaLight area = entry.Light;
                        if (area.m_Shadows
                            || area.IsShadowCubeAnimated
                            || !SnapshotMatches(in batch.CachedSnapshots[v], entry.InstanceId, area, area.m_Intensity, area.m_Color, area.m_Cube!, area.m_ProxyMaterial!))
                        {
                            cacheMatches = false;
                            break;
                        }
                    }
                }
            }

            if (visibleCount == 0)
            {
                ClearCameraBatchIfPresent(camId);
            }
            else if (cacheMatches)
            {
                // Steady state: exact ordered visible light set and every parameter match the attached CommandBuffer.
                if (!batch!.DepthModeSet)
                {
                    cam.depthTextureMode |= DepthTextureMode.Depth;
                    batch.DepthModeSet = true;
                }

                BatchesCacheHit++;
            }
            else
            {
                batch ??= GetOrCreateCameraBatch(cam, camId);
                CommandBuffer buf = batch.Buffer!;
                buf.Clear();
                buf.DisableShaderKeyword("SCENEVIEWCAMERA");
                if (isOptic)
                    buf.EnableShaderKeyword("OPTICCAMERA");
                else
                    buf.DisableShaderKeyword("OPTICCAMERA");

                int prevCachedCount = batch.CachedCount;
                batch.EnsureSnapshotCapacity(visibleCount);

                uint activeKwMask = 0;
                bool hasKwState = false;
                bool anyDynamic = false;

                // Pass 2: record batched CommandBuffer and capture exact snapshots when cacheable.
                for (int v = 0; v < visibleCount; v++)
                {
                    ref LightEntry entry = ref _entries[_visibleIndices[v]];
                    AreaLight area = entry.Light;
                    float intensity = area.m_Intensity;
                    Color color = area.m_Color;
                    Mesh cube = area.m_Cube!;
                    Material proxyMat = area.m_ProxyMaterial!;

                    uint flagsAndPass = BuildFlagsAndPass(area);
                    uint desiredMask = flagsAndPass & 0x3Fu;
                    bool drawShadowRenderer = (flagsAndPass & FlagDrawShadowRenderer) != 0;

                    if (!hasKwState)
                    {
                        EmitAllLightKeywords(buf, desiredMask);
                        activeKwMask = desiredMask;
                        hasKwState = true;
                    }
                    else if (desiredMask != activeKwMask)
                    {
                        EmitChangedLightKeywords(buf, desiredMask, desiredMask ^ activeKwMask);
                        activeKwMask = desiredMask;
                    }

                    buf.SetGlobalVector(_idLightPos, area.vector3_3);
                    buf.SetGlobalVector(_idLightDir, area.vector3_4);
                    Color scaledColor = isGamma
                        ? color * intensity
                        : new Color(
                            Mathf.GammaToLinearSpace(color.r * intensity),
                            Mathf.GammaToLinearSpace(color.g * intensity),
                            Mathf.GammaToLinearSpace(color.b * intensity),
                            1f);
                    buf.SetGlobalVector(_idLightColor, scaledColor);
                    buf.SetGlobalFloat(_idSpecularScale, area.m_SpecularScale);
                    buf.SetGlobalFloat(_idHardness, area.m_Hardness);
                    buf.SetGlobalFloat(_idAtanFov, area._atanFov);

                    buf.SetGlobalFloat(_idLightAsQuad, 0f);
                    buf.SetGlobalMatrix(_idLightVerts, area.matrix4x4_0);
                    buf.SetGlobalMatrix(_idShadowProjectionMatrix, area.matrix4x4_3);
                    buf.SetGlobalMatrix(_idClipCube, area.matrix4x4_2);

                    if (area.m_Shadows)
                    {
                        anyDynamic = true;
                        area.SetUpShadowmapForSampling(buf);
                    }

                    if (area.IsShadowCubeAnimated)
                    {
                        anyDynamic = true;
                        area.FillShadowCubePlanes(area.ShadowCube, area._shadowCubePlanes, ref area._lastShadowCubeBounds);
                    }

                    if (area.bool_1)
                    {
                        buf.SetGlobalFloat(_idShadowPlaneFeather, area.ShadowFeather);
                        buf.SetGlobalVectorArray(_idShadowPlanes, area._shadowCubePlanes);
                    }

                    if (area.bool_2)
                    {
                        buf.SetGlobalFloat(_idInvertedShadowPlaneFeather, area.InvertedShadowFeather);
                        buf.SetGlobalVectorArray(_idInvertedShadowPlanes, area._invertedShadowCubePlanes);
                    }

                    if (drawShadowRenderer)
                    {
                        buf.DrawRenderer(area.ShadowRendererToDraw, area.ShadowRendererMaterial);
                    }
                    else
                    {
                        buf.DrawMesh(cube, area.matrix4x4_1, proxyMat, 0, 0);
                    }

                    int pass = area.int_1;
                    if (drawShadowRenderer)
                    {
                        pass += 2;
                        if (area.IsShadowRendererInverted)
                            pass += 2;
                    }

                    buf.DrawMesh(cube, area.matrix4x4_1, proxyMat, 0, pass);

                    if (!anyDynamic)
                    {
                        CaptureSnapshot(
                            ref batch.CachedSnapshots[v],
                            entry.InstanceId,
                            flagsAndPass,
                            area,
                            intensity,
                            color,
                            cube,
                            proxyMat);
                    }
                }

                bool emittedTrailingClear = false;
                if (needTrailingClear)
                {
                    if (TryResolveClearStencil(cam, batch, out Mesh? clearQuad, out Material? clearMat))
                    {
                        // Restore screen stencil 128/129 -> 192 after ShadowRendererToDraw lights
                        // so any TubeLight CommandBuffer executing after this batch still sees 192.
                        buf.DrawMesh(clearQuad!, Matrix4x4.identity, clearMat!);
                        emittedTrailingClear = true;
                        TrailingStencilRestores++;
                    }
                    else
                    {
                        anyDynamic = true;
                    }
                }

                if (anyDynamic)
                {
                    batch.CachedCount = Math.Max(prevCachedCount, visibleCount);
                    batch.InvalidateCache();
                }
                else
                {
                    if (prevCachedCount > visibleCount)
                    {
                        Array.Clear(batch.CachedSnapshots, visibleCount, prevCachedCount - visibleCount);
                    }
                    batch.CachedIsOptic = isOptic;
                    batch.CachedIsGamma = isGamma;
                    batch.CachedHasTrailingClearStencil = emittedTrailingClear;
                    batch.CachedCount = visibleCount;
                    batch.HasCachedRecord = true;
                }

                if (!batch.Attached)
                {
                    AttachBatchAfterClearStencil(cam, buf);
                    batch.Attached = true;
                }

                if (!batch.DepthModeSet)
                {
                    cam.depthTextureMode |= DepthTextureMode.Depth;
                    batch.DepthModeSet = true;
                }

                BatchesRebuilt++;
            }

            LightsDrawn += visibleCount;
            LightsCulled += culledCount;
            CameraBatchesRun++;
        }
        catch (Exception ex)
        {
            Deactivate(clearDeadLightsOnly: false);
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "AreaLightBatchOpt.OnCameraPreCull");
        }
        finally
        {
            _inPreCull = false;
        }
    }

    private static bool TryResolveClearStencil(Camera cam, CameraBatchState batch, out Mesh? quad, out Material? mat)
    {
        if (IsUnityAlive(batch.ClearStencilMat) && IsUnityAlive(batch.ClearStencilQuad))
        {
            mat = batch.ClearStencilMat;
            quad = batch.ClearStencilQuad;
            return true;
        }

        batch.ReleaseClearStencilAssets();

        AreaLightManager? mgr = cam.GetComponent<AreaLightManager>();
        if (IsUnityAlive(mgr))
        {
            if (AreaLightManagerClearMatRef != null && AreaLightManagerQuadMeshRef != null)
            {
                Material? mgrMat = AreaLightManagerClearMatRef(mgr!);
                Mesh? mgrQuad = AreaLightManagerQuadMeshRef(mgr!);
                if (IsUnityAlive(mgrMat) && IsUnityAlive(mgrQuad))
                {
                    batch.ClearStencilMat = mgrMat;
                    batch.ClearStencilQuad = mgrQuad;
                    batch.OwnsClearStencilAssets = false;
                    mat = mgrMat;
                    quad = mgrQuad;
                    return true;
                }
            }

            if (IsUnityAlive(mgr!.ClearStencilShader))
            {
                return CreateOwnedClearStencilAssets(batch, mgr.ClearStencilShader, out quad, out mat);
            }
        }

        Shader? fallbackShader = Shader.Find("Hidden/ClearStencil");
        if (IsUnityAlive(fallbackShader))
        {
            return CreateOwnedClearStencilAssets(batch, fallbackShader!, out quad, out mat);
        }

        quad = null;
        mat = null;
        return false;
    }

    private static bool CreateOwnedClearStencilAssets(CameraBatchState batch, Shader shader, out Mesh? quad, out Material? mat)
    {
        Material createdMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        batch.ClearStencilMat = createdMat;
        batch.OwnsClearStencilAssets = true;
        createdMat.SetFloat(_idStencilValue, AreaLightBatchPolicy.StencilBaselineValue);

        Mesh createdQuad = AmbientLight.GetQuadMesh();
        createdQuad.hideFlags = HideFlags.HideAndDontSave;
        batch.ClearStencilQuad = createdQuad;

        mat = createdMat;
        quad = createdQuad;
        return true;
    }

    private static CameraBatchState? TryGetCameraBatch(Camera cam, int camId)
    {
        if (CameraBatches.TryGetValue(camId, out CameraBatchState? existing))
        {
            if (existing.CameraRef.TryGetTarget(out Camera? target) && ReferenceEquals(target, cam) && existing.Buffer != null)
                return existing;

            existing.Dispose(removeFromCamera: true);
            CameraBatches.Remove(camId);
        }

        return null;
    }

    private static CameraBatchState GetOrCreateCameraBatch(Camera cam, int camId)
    {
        CameraBatchState? existing = TryGetCameraBatch(cam, camId);
        if (existing != null)
            return existing;

        var state = new CameraBatchState(cam);
        CameraBatches[camId] = state;
        return state;
    }

    /// <summary>
    /// Attaches "AreaLights (Batched)" immediately after AreaLightManager's "ClearStencil For AreaLight"
    /// at CameraEvent.AfterImageEffectsOpaque, preserving relative order of any trailing buffers
    /// (e.g. TubeLights or TraceSix GiGlassCamera) so AreaLights never invert after glass capture.
    /// Uses native CommandBuffer.m_Ptr identity (GetCommandBuffers returns fresh managed wrappers),
    /// protects any pre-anchor duplicate occurrences, and guarantees trailing buffers re-attach via finally.
    /// Runs once per camera on initial attach (zero per-frame overhead).
    /// </summary>
    private static void AttachBatchAfterClearStencil(Camera cam, CommandBuffer buf)
    {
        CommandBuffer[] existing = cam.GetCommandBuffers(AreaLightEvent);
        if (existing == null || existing.Length == 0)
        {
            cam.AddCommandBuffer(AreaLightEvent, buf);
            return;
        }

        IntPtr bufPtr = GetCmdBufPtr(buf);
        string?[] names = new string?[existing.Length];
        for (int i = 0; i < existing.Length; i++)
            names[i] = existing[i]?.name;

        int anchorIdx = AreaLightBatchPolicy.FindClearStencilAnchorIndex(names);
        int trailingStart = anchorIdx + 1;

        // Deduplicate buf if it is already attached on this camera (checked by native m_Ptr because
        // Camera.GetCommandBuffers allocates new managed wrapper instances on each call).
        bool alreadyPresent = false;
        for (int i = 0; i < existing.Length; i++)
        {
            CommandBuffer cb = existing[i];
            if (cb == null)
                continue;
            if (ReferenceEquals(cb, buf) || (bufPtr != IntPtr.Zero && GetCmdBufPtr(cb) == bufPtr))
            {
                alreadyPresent = true;
                break;
            }
        }

        if (alreadyPresent)
            cam.RemoveCommandBuffer(AreaLightEvent, buf);

        if (trailingStart >= existing.Length)
        {
            cam.AddCommandBuffer(AreaLightEvent, buf);
            return;
        }

        // Camera.RemoveCommandBuffer removes every occurrence of a native RenderingCommandBuffer*,
        // so track any native pointers present at <= anchorIdx to avoid deleting pre-anchor buffers.
        HashSet<IntPtr>? preAnchorPtrs = null;
        if (anchorIdx >= 0 && CmdBufPtrRef != null)
        {
            preAnchorPtrs = new HashSet<IntPtr>();
            for (int i = 0; i <= anchorIdx; i++)
            {
                IntPtr p = GetCmdBufPtr(existing[i]);
                if (p != IntPtr.Zero)
                    preAnchorPtrs.Add(p);
            }
        }

        var trailing = new List<CommandBuffer>(existing.Length - trailingStart);
        for (int i = trailingStart; i < existing.Length; i++)
        {
            CommandBuffer cb = existing[i];
            if (cb == null)
                continue;

            IntPtr cbPtr = GetCmdBufPtr(cb);
            if (ReferenceEquals(cb, buf) || (bufPtr != IntPtr.Zero && cbPtr == bufPtr))
                continue;
            if (preAnchorPtrs != null && cbPtr != IntPtr.Zero && preAnchorPtrs.Contains(cbPtr))
                continue;

            cam.RemoveCommandBuffer(AreaLightEvent, cb);
            trailing.Add(cb);
        }

        try
        {
            cam.AddCommandBuffer(AreaLightEvent, buf);
        }
        finally
        {
            for (int i = 0; i < trailing.Count; i++)
            {
                cam.AddCommandBuffer(AreaLightEvent, trailing[i]);
            }
        }
    }

    private static void ClearCameraBatchIfPresent(int camId)
    {
        if (!CameraBatches.TryGetValue(camId, out CameraBatchState? existing))
            return;

        if (!existing.HasCachedRecord && (existing.Buffer == null || existing.Buffer.sizeInBytes == 0))
            return;

        existing.InvalidateCache();
        if (existing.Buffer != null && existing.Buffer.sizeInBytes > 0)
        {
            // Keep the 0-byte buffer pinned in its AfterImageEffectsOpaque slot ahead of foreign
            // passes (e.g. TraceSix GiGlassCamera) instead of detaching and re-appending at tail.
            existing.Buffer.Clear();
        }
    }

    private static void PruneDeadCameras()
    {
        DeadCameraIds.Clear();
        foreach (KeyValuePair<int, CameraBatchState> pair in CameraBatches)
        {
            if (!pair.Value.CameraRef.TryGetTarget(out Camera? cam) || !IsUnityAlive(cam))
                DeadCameraIds.Add(pair.Key);
        }

        for (int i = 0; i < DeadCameraIds.Count; i++)
        {
            int id = DeadCameraIds[i];
            if (CameraBatches.TryGetValue(id, out CameraBatchState? st))
            {
                st.Dispose(removeFromCamera: false);
                CameraBatches.Remove(id);
            }
        }

        DeadCameraIds.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatrixEquals(in Matrix4x4 a, in Matrix4x4 b)
    {
        return AreaLightBatchPolicy.FloatEquals(a.m00, b.m00)
            && AreaLightBatchPolicy.FloatEquals(a.m01, b.m01)
            && AreaLightBatchPolicy.FloatEquals(a.m02, b.m02)
            && AreaLightBatchPolicy.FloatEquals(a.m03, b.m03)
            && AreaLightBatchPolicy.FloatEquals(a.m10, b.m10)
            && AreaLightBatchPolicy.FloatEquals(a.m11, b.m11)
            && AreaLightBatchPolicy.FloatEquals(a.m12, b.m12)
            && AreaLightBatchPolicy.FloatEquals(a.m13, b.m13)
            && AreaLightBatchPolicy.FloatEquals(a.m20, b.m20)
            && AreaLightBatchPolicy.FloatEquals(a.m21, b.m21)
            && AreaLightBatchPolicy.FloatEquals(a.m22, b.m22)
            && AreaLightBatchPolicy.FloatEquals(a.m23, b.m23);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatrixEqualsFull(in Matrix4x4 a, in Matrix4x4 b)
    {
        return AreaLightBatchPolicy.FloatEquals(a.m00, b.m00)
            && AreaLightBatchPolicy.FloatEquals(a.m01, b.m01)
            && AreaLightBatchPolicy.FloatEquals(a.m02, b.m02)
            && AreaLightBatchPolicy.FloatEquals(a.m03, b.m03)
            && AreaLightBatchPolicy.FloatEquals(a.m10, b.m10)
            && AreaLightBatchPolicy.FloatEquals(a.m11, b.m11)
            && AreaLightBatchPolicy.FloatEquals(a.m12, b.m12)
            && AreaLightBatchPolicy.FloatEquals(a.m13, b.m13)
            && AreaLightBatchPolicy.FloatEquals(a.m20, b.m20)
            && AreaLightBatchPolicy.FloatEquals(a.m21, b.m21)
            && AreaLightBatchPolicy.FloatEquals(a.m22, b.m22)
            && AreaLightBatchPolicy.FloatEquals(a.m23, b.m23)
            && AreaLightBatchPolicy.FloatEquals(a.m30, b.m30)
            && AreaLightBatchPolicy.FloatEquals(a.m31, b.m31)
            && AreaLightBatchPolicy.FloatEquals(a.m32, b.m32)
            && AreaLightBatchPolicy.FloatEquals(a.m33, b.m33);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BuildFlagsAndPass(AreaLight area)
    {
        uint flags = 0;
        if (area.m_Negative) flags |= KwNegative;
        if (area.m_Ambient) flags |= KwAmbient;
        if (area.m_Spot) flags |= KwSpotlight;
        if (area.m_Specular && !area.m_Negative && !area.m_Ambient) flags |= KwSpecular;
        if (area.bool_1) flags |= KwShadowCubePlanes;
        if (area.bool_2) flags |= KwInvertedShadowCubePlanes;
        if (area.bool_3 && IsUnityAlive(area.ShadowRendererToDraw) && IsUnityAlive(area.ShadowRendererMaterial))
            flags |= FlagDrawShadowRenderer;
        if (area.IsShadowRendererInverted) flags |= FlagShadowRendererInverted;
        flags |= (uint)(area.int_1 & 0xFF) << PassShift;
        return flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashVector4Array(Vector4[]? arr)
    {
        if (arr == null)
            return 0UL;

        ulong h = 14695981039346656037UL ^ (ulong)arr.Length;
        for (int i = 0; i < arr.Length; i++)
        {
            Vector4 v = arr[i];
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.x)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.y)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.z)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.w)) * 1099511628211UL;
        }
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SnapshotMatches(
        in LightRenderSnapshot snap,
        int instanceId,
        AreaLight area,
        float intensity,
        Color color,
        Mesh cube,
        Material proxyMat)
    {
        uint flagsAndPass = BuildFlagsAndPass(area);
        if (snap.InstanceId != instanceId
            || snap.FlagsAndPass != flagsAndPass
            || !AreaLightBatchPolicy.FloatEquals(snap.Intensity, intensity)
            || !AreaLightBatchPolicy.FloatEquals(snap.Color.r, color.r)
            || !AreaLightBatchPolicy.FloatEquals(snap.Color.g, color.g)
            || !AreaLightBatchPolicy.FloatEquals(snap.Color.b, color.b)
            || !AreaLightBatchPolicy.FloatEquals(snap.Color.a, color.a)
            || !AreaLightBatchPolicy.FloatEquals(snap.SpecularScale, area.m_SpecularScale)
            || !AreaLightBatchPolicy.FloatEquals(snap.Hardness, area.m_Hardness)
            || !AreaLightBatchPolicy.FloatEquals(snap.AtanFov, area._atanFov)
            || !ReferenceEquals(snap.Cube, cube)
            || !ReferenceEquals(snap.ProxyMaterial, proxyMat))
        {
            return false;
        }

        Vector3 pos = area.vector3_3;
        Vector3 dir = area.vector3_4;
        if (!AreaLightBatchPolicy.FloatEquals(snap.LightPos.x, pos.x)
            || !AreaLightBatchPolicy.FloatEquals(snap.LightPos.y, pos.y)
            || !AreaLightBatchPolicy.FloatEquals(snap.LightPos.z, pos.z)
            || !AreaLightBatchPolicy.FloatEquals(snap.LightDir.x, dir.x)
            || !AreaLightBatchPolicy.FloatEquals(snap.LightDir.y, dir.y)
            || !AreaLightBatchPolicy.FloatEquals(snap.LightDir.z, dir.z))
        {
            return false;
        }

        if (!MatrixEqualsFull(in snap.M0, in area.matrix4x4_0)
            || !MatrixEqualsFull(in snap.M1, in area.matrix4x4_1)
            || !MatrixEqualsFull(in snap.M2, in area.matrix4x4_2)
            || !MatrixEqualsFull(in snap.M3, in area.matrix4x4_3))
        {
            return false;
        }

        if (area.bool_1)
        {
            if (!AreaLightBatchPolicy.FloatEquals(snap.ShadowFeather, area.ShadowFeather)
                || !ReferenceEquals(snap.ShadowCubePlanesRef, area._shadowCubePlanes)
                || snap.ShadowPlanesHash != HashVector4Array(area._shadowCubePlanes))
            {
                return false;
            }
        }

        if (area.bool_2)
        {
            if (!AreaLightBatchPolicy.FloatEquals(snap.InvertedShadowFeather, area.InvertedShadowFeather)
                || !ReferenceEquals(snap.InvertedShadowCubePlanesRef, area._invertedShadowCubePlanes)
                || snap.InvertedShadowPlanesHash != HashVector4Array(area._invertedShadowCubePlanes))
            {
                return false;
            }
        }

        if ((flagsAndPass & FlagDrawShadowRenderer) != 0)
        {
            if (!ReferenceEquals(snap.ShadowRendererToDraw, area.ShadowRendererToDraw)
                || !ReferenceEquals(snap.ShadowRendererMaterial, area.ShadowRendererMaterial))
            {
                return false;
            }
        }

        return true;
    }

    private static void CaptureSnapshot(
        ref LightRenderSnapshot snap,
        int instanceId,
        uint flagsAndPass,
        AreaLight area,
        float intensity,
        Color color,
        Mesh cube,
        Material proxyMat)
    {
        snap.InstanceId = instanceId;
        snap.FlagsAndPass = flagsAndPass;
        snap.Intensity = intensity;
        snap.Color = color;
        snap.SpecularScale = area.m_SpecularScale;
        snap.Hardness = area.m_Hardness;
        snap.AtanFov = area._atanFov;
        snap.LightPos = area.vector3_3;
        snap.LightDir = area.vector3_4;
        snap.M0 = area.matrix4x4_0;
        snap.M1 = area.matrix4x4_1;
        snap.M2 = area.matrix4x4_2;
        snap.M3 = area.matrix4x4_3;
        snap.Cube = cube;
        snap.ProxyMaterial = proxyMat;

        if (area.bool_1)
        {
            snap.ShadowFeather = area.ShadowFeather;
            snap.ShadowCubePlanesRef = area._shadowCubePlanes;
            snap.ShadowPlanesHash = HashVector4Array(area._shadowCubePlanes);
        }
        else
        {
            snap.ShadowFeather = 0f;
            snap.ShadowCubePlanesRef = null;
            snap.ShadowPlanesHash = 0UL;
        }

        if (area.bool_2)
        {
            snap.InvertedShadowFeather = area.InvertedShadowFeather;
            snap.InvertedShadowCubePlanesRef = area._invertedShadowCubePlanes;
            snap.InvertedShadowPlanesHash = HashVector4Array(area._invertedShadowCubePlanes);
        }
        else
        {
            snap.InvertedShadowFeather = 0f;
            snap.InvertedShadowCubePlanesRef = null;
            snap.InvertedShadowPlanesHash = 0UL;
        }

        if ((flagsAndPass & FlagDrawShadowRenderer) != 0)
        {
            snap.ShadowRendererToDraw = area.ShadowRendererToDraw;
            snap.ShadowRendererMaterial = area.ShadowRendererMaterial;
        }
        else
        {
            snap.ShadowRendererToDraw = null;
            snap.ShadowRendererMaterial = null;
        }
    }

    private static void RefreshWorldBounds(ref LightEntry entry, Mesh cube, in Matrix4x4 m)
    {
        Bounds local = cube.bounds;
        Vector3 lc = local.center;
        Vector3 le = local.extents;

        entry.Cx = m.m00 * lc.x + m.m01 * lc.y + m.m02 * lc.z + m.m03;
        entry.Cy = m.m10 * lc.x + m.m11 * lc.y + m.m12 * lc.z + m.m13;
        entry.Cz = m.m20 * lc.x + m.m21 * lc.y + m.m22 * lc.z + m.m23;

        entry.Ex = Math.Abs(m.m00) * le.x + Math.Abs(m.m01) * le.y + Math.Abs(m.m02) * le.z + BoundsEpsilon;
        entry.Ey = Math.Abs(m.m10) * le.x + Math.Abs(m.m11) * le.y + Math.Abs(m.m12) * le.z + BoundsEpsilon;
        entry.Ez = Math.Abs(m.m20) * le.x + Math.Abs(m.m21) * le.y + Math.Abs(m.m22) * le.z + BoundsEpsilon;

        entry.CachedMatrix = m;
        entry.CachedCube = cube;
        entry.BoundsValid = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitAllLightKeywords(CommandBuffer buf, uint mask)
    {
        if ((mask & KwNegative) != 0) buf.EnableShaderKeyword("NEGATIVE"); else buf.DisableShaderKeyword("NEGATIVE");
        if ((mask & KwAmbient) != 0) buf.EnableShaderKeyword("AMBIENT"); else buf.DisableShaderKeyword("AMBIENT");
        if ((mask & KwSpotlight) != 0) buf.EnableShaderKeyword("SPOTLIGHT"); else buf.DisableShaderKeyword("SPOTLIGHT");
        if ((mask & KwSpecular) != 0) buf.EnableShaderKeyword("SPECULAR"); else buf.DisableShaderKeyword("SPECULAR");
        if ((mask & KwShadowCubePlanes) != 0) buf.EnableShaderKeyword("SHADOWCUBEPLANES"); else buf.DisableShaderKeyword("SHADOWCUBEPLANES");
        if ((mask & KwInvertedShadowCubePlanes) != 0) buf.EnableShaderKeyword("INVERTEDSHADOWCUBEPLANES"); else buf.DisableShaderKeyword("INVERTEDSHADOWCUBEPLANES");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitChangedLightKeywords(CommandBuffer buf, uint mask, uint diff)
    {
        if ((diff & KwNegative) != 0) { if ((mask & KwNegative) != 0) buf.EnableShaderKeyword("NEGATIVE"); else buf.DisableShaderKeyword("NEGATIVE"); }
        if ((diff & KwAmbient) != 0) { if ((mask & KwAmbient) != 0) buf.EnableShaderKeyword("AMBIENT"); else buf.DisableShaderKeyword("AMBIENT"); }
        if ((diff & KwSpotlight) != 0) { if ((mask & KwSpotlight) != 0) buf.EnableShaderKeyword("SPOTLIGHT"); else buf.DisableShaderKeyword("SPOTLIGHT"); }
        if ((diff & KwSpecular) != 0) { if ((mask & KwSpecular) != 0) buf.EnableShaderKeyword("SPECULAR"); else buf.DisableShaderKeyword("SPECULAR"); }
        if ((diff & KwShadowCubePlanes) != 0) { if ((mask & KwShadowCubePlanes) != 0) buf.EnableShaderKeyword("SHADOWCUBEPLANES"); else buf.DisableShaderKeyword("SHADOWCUBEPLANES"); }
        if ((diff & KwInvertedShadowCubePlanes) != 0) { if ((mask & KwInvertedShadowCubePlanes) != 0) buf.EnableShaderKeyword("INVERTEDSHADOWCUBEPLANES"); else buf.DisableShaderKeyword("INVERTEDSHADOWCUBEPLANES"); }
    }
}
