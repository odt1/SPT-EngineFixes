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
        public bool DetachedFromPreCull;
        public bool BoundsValid;
        public Mesh? CachedCube;
        public Material? LastLutMaterial;
        public Matrix4x4 CachedMatrix;
        public float Cx, Cy, Cz;
        public float Ex, Ey, Ez;
    }

    private sealed class CameraBatchState
    {
        public readonly WeakReference<Camera> CameraRef;
        public CommandBuffer? Buffer;
        public bool Attached;
        public bool DepthModeSet;

        public CameraBatchState(Camera cam)
        {
            CameraRef = new WeakReference<Camera>(cam);
            Buffer = new CommandBuffer { name = "AreaLights (Batched)" };
        }

        public void Dispose(bool removeFromCamera)
        {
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

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static readonly Plane[] ScratchPlanes = new Plane[6];
    private static readonly Dictionary<int, int> IndexById = new(64);
    private static readonly Dictionary<int, CameraBatchState> CameraBatches = new(4);
    private static readonly List<int> DeadCameraIds = new(4);

    private static LightEntry[] _entries = Array.Empty<LightEntry>();
    private static int _entryCount;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _active;
    private static bool _preCullSubscribed;
    private static int _pruneCounter;

    // Shader property IDs matching AreaLight.SetShaderIDs()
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
        for (int i = _entryCount - 1; i >= 0; i--)
        {
            ref LightEntry entry = ref _entries[i];
            AreaLight light = entry.Light;
            if (!IsUnityAlive(light))
            {
                RemoveEntryAt(i);
                continue;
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
        }

        _entries[last] = default;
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

        if (!IsUnityAlive(cam))
            return;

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
                DetachCameraBatchIfPresent(cam, camId);
                return;
            }

            // Periodically prune dead cameras from weak-ref dictionary.
            if ((++_pruneCounter & 127) == 0 && CameraBatches.Count > 0)
                PruneDeadCameras();

            GeometryUtility.CalculateFrustumPlanes(cam, ScratchPlanes);
            Frustum6 frustum = Frustum6.FromPlanes(ScratchPlanes);
            bool isGamma = QualitySettings.activeColorSpace == ColorSpace.Gamma;

            CameraBatchState? batch = null;
            CommandBuffer? buf = null;
            int visibleCount = 0;
            int culledCount = 0;
            uint activeKwMask = 0;
            bool hasKwState = false;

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
                    if (IsUnityAlive(area.m_SourceRenderer) && area.m_SourceRenderer.enabled)
                        area.m_SourceRenderer.enabled = false;
                    continue;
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

                if (buf == null)
                {
                    batch = GetOrCreateCameraBatch(cam, camId);
                    buf = batch.Buffer!;
                    buf.Clear();
                    buf.DisableShaderKeyword("SCENEVIEWCAMERA");
                    if (isOptic)
                        buf.EnableShaderKeyword("OPTICCAMERA");
                    else
                        buf.DisableShaderKeyword("OPTICCAMERA");
                }

                uint desiredMask = 0;
                if (area.m_Negative) desiredMask |= KwNegative;
                if (area.m_Ambient) desiredMask |= KwAmbient;
                if (area.m_Spot) desiredMask |= KwSpotlight;
                if (area.m_Specular && !area.m_Negative && !area.m_Ambient) desiredMask |= KwSpecular;
                if (area.bool_1) desiredMask |= KwShadowCubePlanes;
                if (area.bool_2) desiredMask |= KwInvertedShadowCubePlanes;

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

                if (!ReferenceEquals(entry.LastLutMaterial, proxyMat))
                {
                    area.SetUpLUTs();
                    entry.LastLutMaterial = proxyMat;
                }

                buf.SetGlobalFloat(_idLightAsQuad, 0f);
                buf.SetGlobalMatrix(_idLightVerts, area.matrix4x4_0);
                buf.SetGlobalMatrix(_idShadowProjectionMatrix, area.matrix4x4_3);
                buf.SetGlobalMatrix(_idClipCube, area.matrix4x4_2);

                if (area.m_Shadows)
                {
                    area.SetUpShadowmapForSampling(buf);
                }

                if (area.IsShadowCubeAnimated)
                {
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

                if (area.bool_3)
                {
                    buf.DrawRenderer(area.ShadowRendererToDraw, area.ShadowRendererMaterial);
                }
                else
                {
                    buf.DrawMesh(cube, area.matrix4x4_1, proxyMat, 0, 0);
                }

                int pass = area.int_1;
                if (area.bool_3)
                {
                    pass += 2;
                    if (area.IsShadowRendererInverted)
                        pass += 2;
                }

                buf.DrawMesh(cube, area.matrix4x4_1, proxyMat, 0, pass);
                visibleCount++;
            }

            if (visibleCount > 0 && batch != null && buf != null)
            {
                if (!batch.Attached)
                {
                    cam.AddCommandBuffer(AreaLightEvent, buf);
                    batch.Attached = true;
                }

                if (!batch.DepthModeSet)
                {
                    cam.depthTextureMode |= DepthTextureMode.Depth;
                    batch.DepthModeSet = true;
                }
            }
            else
            {
                DetachCameraBatchIfPresent(cam, camId);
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
    }

    private static CameraBatchState GetOrCreateCameraBatch(Camera cam, int camId)
    {
        if (CameraBatches.TryGetValue(camId, out CameraBatchState? existing))
        {
            if (existing.CameraRef.TryGetTarget(out Camera? target) && ReferenceEquals(target, cam) && existing.Buffer != null)
                return existing;

            existing.Dispose(removeFromCamera: true);
            CameraBatches.Remove(camId);
        }

        var state = new CameraBatchState(cam);
        CameraBatches[camId] = state;
        return state;
    }

    private static void DetachCameraBatchIfPresent(Camera cam, int camId)
    {
        if (!CameraBatches.TryGetValue(camId, out CameraBatchState? existing))
            return;

        if (existing.Attached && existing.Buffer != null)
        {
            existing.Buffer.Clear();
            cam.RemoveCommandBuffer(AreaLightEvent, existing.Buffer);
            existing.Attached = false;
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
        return a.m00 == b.m00 && a.m01 == b.m01 && a.m02 == b.m02 && a.m03 == b.m03
            && a.m10 == b.m10 && a.m11 == b.m11 && a.m12 == b.m12 && a.m13 == b.m13
            && a.m20 == b.m20 && a.m21 == b.m21 && a.m22 == b.m22 && a.m23 == b.m23;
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
