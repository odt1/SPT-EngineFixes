using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using DeferredDecals;
using EFT.Ballistics;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room fix for four vanilla DeferredDecalRenderer bugs in EFT 0.16.9.40743:
/// 1. Broken CullingGroup culling: CreateDynamicDecals never sets CullingGroupSphereIndex (all
///    slots stay 0), OnPreCullCameraRender never configures SetBoundingSphereCount,
///    SetBoundingDistances, or SetDistanceReferencePoint, and DrawDynamicDecals checks band index
///    0 &lt; _cullDistance (always true) without ever testing frustum visibility or rebuilding on
///    camera motion. Every spawned dynamic decal across the whole map is drawn every frame on
///    both FPS Camera and BaseOpticCamera (500 vanilla, 2,048 with decal-limit mods -> 4,098
///    draws scoped). Replaced with zero-alloc cached squared-distance + 6-plane frustum culling
///    (magnification-aware on OpticCamera) and FOV-scaled stationary/unchanged-set caching.
///    NOTE: Intentionally leaves DynamicDeferredDecalRenderer.CullingGroupSphereIndex at vanilla's
///    in-bounds value (0) because SetMaxDynamicDecals never resizes _dynamicDecalsBoundingSpheres.
/// 2. Permanent Material leak in DynamicDeferredDecalRenderer.Init: every tiled bullet hit
///    allocates a brand-new `new Material(mat)` and never destroys the previous clone. Replaced
///    with a shared base material plus reusable MaterialPropertyBlock for `_UvStartEnd` (with
///    tracked temporary clone materialization on live OFF restore, cleaned up on toggle back ON
///    or teardown).
/// 3. Wasted fullscreen GBuffer2 normal copies: UpdateBuffer allocates `_normalsId` and blits
///    `GBuffer2 -> _normalsId` even when 0 dynamic or 0 static decals are drawn.
/// 4. Per-hit static ManagedMesh vertex re-uploads: PasteProjectorIntoMiddle called
///    UpdateInnerMesh() (re-uploading all 24 * _maxDecals vertices across 6 channels) on every
///    single pellet/bullet impact instead of coalescing once per frame before rendering.
///
/// Compatibility:
/// - FumsCustoms transpiles DeferredDecalRenderer.GetDynamicDecal (set_parent); we use a Postfix
///   only so FumsCustoms runs untouched.
/// - HollywoodFX adjusts _maxDecals/_maxDynamicDecals, spawns a secondary HFX Decals prefab, and
///   calls AddCubeToMesh via DecalPainter; per-renderer UV cleanup and dynamic slot resizing keep
///   both renderers isolated and intact.
/// - DERP patches OnPreCullCameraRender/OnPreCameraRender (Tier 3 SkipExternalDecals); our
///   prefixes run at Priority.Last and honor `bool __runOriginal`.
/// - FIKA / Headless: client-only rendering; completely dormant on FIKA Headless, per-camera
///   state supports Spectator/FreeCam seamlessly.
/// </summary>
internal static class DynamicDecalOpt
{
    private struct DecalSlot
    {
        public Vector3 Position;
        public float Radius;
        public Matrix4x4 ModelMatrix;
        public Vector4 UvStartEnd;
        public bool HasUvOverride;
        public bool Active;
    }

    private readonly struct FallbackCloneRecord
    {
        public readonly WeakReference<DynamicDeferredDecalRenderer> DecalRef;
        public readonly Material BaseMaterial;
        public readonly Material ClonedMaterial;

        public FallbackCloneRecord(DynamicDeferredDecalRenderer decal, Material baseMat, Material cloneMat)
        {
            DecalRef = new WeakReference<DynamicDeferredDecalRenderer>(decal);
            BaseMaterial = baseMat;
            ClonedMaterial = cloneMat;
        }
    }

    private sealed class CamDynamicState
    {
        public readonly WeakReference<Camera> CamRef;
        public Vector3 LastCamPos;
        public Vector3 LastCamFwd;
        public Vector3 LastCamUp;
        public float LastCamFov;
        public float LastCamAspect;
        public bool LastAllowHdr;
        public int LastDecalsGen = -1;
        public int LastVisibleCount = -1;
        public int[]? LastVisibleIndices;
        public bool BufferPopulated;

        public CamDynamicState(Camera cam)
        {
            CamRef = new WeakReference<Camera>(cam);
        }

        public void CopyVisibleIndices(int[] src, int count)
        {
            if (count <= 0)
            {
                LastVisibleCount = 0;
                return;
            }

            if (LastVisibleIndices == null || LastVisibleIndices.Length < count)
                LastVisibleIndices = new int[Math.Max(count, 32)];

            Array.Copy(src, LastVisibleIndices, count);
            LastVisibleCount = count;
        }
    }

    private sealed class RendererState
    {
        public DecalSlot[] Slots = Array.Empty<DecalSlot>();
        public int ActiveHighWater;
        public int DecalsGeneration;
        public bool SlotsSynced;
        public readonly Dictionary<int, CamDynamicState> CamStates = new(4);
    }

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static readonly AccessTools.FieldRef<CommandBuffer, IntPtr>? CmdBufPtrRef = BindCmdBufPtr();

    private static ConditionalWeakTable<DeferredDecalRenderer, RendererState> _states = new();
    private static readonly List<WeakReference<DeferredDecalRenderer>> TrackedRenderers = new(2);
    private static readonly Dictionary<int, Vector4> TiledUvByDecalId = new(256);
    private static readonly List<FallbackCloneRecord> FallbackVanillaClones = new(64);
    private static readonly HashSet<DeferredDecalRenderer.ManagedMesh> DirtyStaticMeshes = new();
    private static readonly List<DeferredDecalRenderer.ManagedMesh> DirtyStaticFlushScratch = new(8);

    // Zero-alloc per-frame scratches (main thread only).
    private static readonly Plane[] FrustumPlanes = new Plane[6];
    private static readonly float[] PackedPlanes24 = new float[24];
    private static int[] _visibleScratch = new int[128];

    private static readonly RenderTargetIdentifier[] Mrt4Hdr =
    {
        BuiltinRenderTextureType.GBuffer0,
        BuiltinRenderTextureType.GBuffer1,
        BuiltinRenderTextureType.GBuffer2,
        BuiltinRenderTextureType.CameraTarget,
    };

    private static readonly RenderTargetIdentifier[] Mrt4Ldr =
    {
        BuiltinRenderTextureType.GBuffer0,
        BuiltinRenderTextureType.GBuffer1,
        BuiltinRenderTextureType.GBuffer2,
        BuiltinRenderTextureType.GBuffer3,
    };

    private static MaterialPropertyBlock? _sharedMpb;
    private static int _uvStartEndId;
    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _lastGate;

    // Telemetry / diagnostic counters (inspectable via ODT-Telemetry)
    public static long DynamicDecalsCulledTotal;
    public static long DynamicDecalsDrawnTotal;
    public static long DynamicRebuildsSkipped;
    public static long EmptyNormalBlitsSkipped;
    public static long MaterialClonesAvoided;
    public static long StaticMeshUploadsCoalesced;

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? BindCachedPtr()
    {
        try { return AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr"); }
        catch { return null; }
    }

    private static AccessTools.FieldRef<CommandBuffer, IntPtr>? BindCmdBufPtr()
    {
        try { return AccessTools.FieldRefAccess<CommandBuffer, IntPtr>("m_Ptr"); }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null) return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCmdBufAlive(CommandBuffer? cb)
    {
        if (cb is null) return false;
        return CmdBufPtrRef != null ? CmdBufPtrRef(cb) != IntPtr.Zero : true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFeatureActive()
    {
        return _initialized
            && !RuntimeGate.IsHeadless
            && RuntimeGate.GateOptimizeDeferredDecals;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;
        _uvStartEndId = Shader.PropertyToID("_UvStartEnd");

        try
        {
            Type tRenderer = typeof(DeferredDecalRenderer);
            Type tDynamic = typeof(DynamicDeferredDecalRenderer);
            Type tManagedMesh = typeof(DeferredDecalRenderer.ManagedMesh);

            MethodInfo? mPreCull = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.OnPreCullCameraRender), new[] { typeof(Camera) });
            MethodInfo? mPreRender = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.OnPreCameraRender), new[] { typeof(Camera) });
            MethodInfo? mUpdate = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.Update), Type.EmptyTypes);
            MethodInfo? mCreateDyn = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.CreateDynamicDecals), Type.EmptyTypes);
            MethodInfo? mDestroyDyn = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.DestroyDynamicDecals), Type.EmptyTypes);
            MethodInfo? mGetDyn = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.GetDynamicDecal),
                new[] { typeof(Vector3), typeof(Vector3), typeof(BallisticCollider), typeof(DeferredDecalRenderer.SingleDecal), typeof(Material), typeof(float) });
            MethodInfo? mClearCam = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.ClearCamData), Type.EmptyTypes);
            MethodInfo? mClear = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.Clear), Type.EmptyTypes);
            MethodInfo? mOnDestroy = AccessTools.Method(tRenderer, nameof(DeferredDecalRenderer.OnDestroy), Type.EmptyTypes);
            MethodInfo? mDynInit = AccessTools.Method(tDynamic, nameof(DynamicDeferredDecalRenderer.Init),
                new[] { typeof(Material), typeof(Mesh), typeof(Vector3), typeof(Vector4), typeof(bool), typeof(int) });
            MethodInfo? mPaste = AccessTools.Method(tManagedMesh, nameof(DeferredDecalRenderer.ManagedMesh.PasteProjectorIntoMiddle),
                new[] { typeof(int), typeof(Vector3[]), typeof(Vector4[]), typeof(Vector3[]), typeof(Vector4[]), typeof(Vector4[]), typeof(Vector4[]) });
            MethodInfo? mMeshDispose = AccessTools.Method(tManagedMesh, nameof(DeferredDecalRenderer.ManagedMesh.Dispose), Type.EmptyTypes);

            if (mPreCull == null || mPreRender == null || mGetDyn == null || mCreateDyn == null || mDynInit == null)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeDeferredDecals, "disabled: DeferredDecalRenderer targets missing");
                return;
            }

            harmony.Patch(mPreCull,
                prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(OnPreCullPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(OnPreCullPostfix)) { priority = Priority.Last });

            harmony.Patch(mPreRender,
                prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(OnPreCameraRenderPrefix)) { priority = Priority.Last });

            if (mUpdate != null)
                harmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(UpdatePrefix)));

            harmony.Patch(mCreateDyn, postfix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(CreateDynamicDecalsPostfix)));
            // Postfix only on GetDynamicDecal so FumsCustoms' DecalParentGuard transpiler executes untouched.
            harmony.Patch(mGetDyn, postfix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(GetDynamicDecalPostfix)));
            harmony.Patch(mDynInit, prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(DynamicDecalInitPrefix)));

            var resetMethod = new HarmonyMethod(typeof(DynamicDecalOpt), nameof(ResetRendererStatePostfix));
            if (mDestroyDyn != null)
            {
                // Prefix removes only this renderer's decal IDs before _dynamicDecals.Clear() so a
                // secondary prefab (e.g. HollywoodFX HFX Decals) never clobbers the live raid renderer.
                harmony.Patch(mDestroyDyn,
                    prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(DestroyDynamicDecalsPrefix)),
                    postfix: resetMethod);
            }
            if (mClear != null) harmony.Patch(mClear, postfix: resetMethod);
            if (mOnDestroy != null) harmony.Patch(mOnDestroy, postfix: resetMethod);
            if (mClearCam != null) harmony.Patch(mClearCam, postfix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(ClearCamDataPostfix)));

            if (mPaste != null)
                harmony.Patch(mPaste, prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(PasteProjectorPrefix)));
            if (mMeshDispose != null)
                harmony.Patch(mMeshDispose, prefix: new HarmonyMethod(typeof(DynamicDecalOpt), nameof(ManagedMeshDisposePrefix)));

            _initialized = true;
            _lastGate = RuntimeGate.GateOptimizeDeferredDecals;

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo("[DynamicDecalOpt] Initialized DeferredDecalRenderer frustum/distance culling, MaterialPropertyBlock leak fix, and static mesh upload coalescing.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, nameof(Init));
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        bool nowGate = RuntimeGate.GateOptimizeDeferredDecals;
        if (nowGate == _lastGate)
            return;
        _lastGate = nowGate;

        if (!nowGate)
        {
            FlushDirtyStaticMeshesSafe();
            MarkAllCamerasDirtyForVanillaRestore(materializeTiledClones: true);
        }
        else
        {
            // Clear attached camera DynamicDecalsBuffers before reclaiming temporary fallback clones
            // so no active CommandBuffer references a destroyed Material, then force a fresh culled rebuild.
            ClearAllCameraDynamicBuffersAndDirty();
            ReclaimFallbackVanillaClones(restoreBaseMaterial: true);
            InvalidateAllCameraStates();
        }
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        FlushDirtyStaticMeshesSafe();
        ClearAllCameraDynamicBuffersAndDirty();
        ReclaimFallbackVanillaClones(restoreBaseMaterial: true);
        DirtyStaticMeshes.Clear();
        DirtyStaticFlushScratch.Clear();
        InvalidateAllCameraStates();
        PruneDeadRenderers();
        if (TrackedRenderers.Count == 0)
            TiledUvByDecalId.Clear();
    }

    public static void Shutdown()
    {
        if (!_initialized)
            return;

        _initialized = false;
        _lastGate = false;
        FlushDirtyStaticMeshesSafe();
        ClearAllCameraDynamicBuffersAndDirty();
        MarkAllCamerasDirtyForVanillaRestore(materializeTiledClones: false);
        ReclaimFallbackVanillaClones(restoreBaseMaterial: true);

        DirtyStaticMeshes.Clear();
        DirtyStaticFlushScratch.Clear();
        TiledUvByDecalId.Clear();
        TrackedRenderers.Clear();
        _states = new ConditionalWeakTable<DeferredDecalRenderer, RendererState>();
        _sharedMpb = null;
        _log = null;
    }

    private static RendererState GetOrTrackState(DeferredDecalRenderer renderer)
    {
        if (_states.TryGetValue(renderer, out RendererState? state))
            return state;

        state = new RendererState();
        _states.Add(renderer, state);
        TrackedRenderers.Add(new WeakReference<DeferredDecalRenderer>(renderer));
        return state;
    }

    private static void PruneDeadRenderers()
    {
        for (int i = TrackedRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedRenderers[i].TryGetTarget(out DeferredDecalRenderer? r) || !IsUnityAlive(r))
                TrackedRenderers.RemoveAt(i);
        }
    }

    private static void InvalidateAllCameraStates()
    {
        for (int i = TrackedRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedRenderers[i].TryGetTarget(out DeferredDecalRenderer? r) || !IsUnityAlive(r))
            {
                TrackedRenderers.RemoveAt(i);
                continue;
            }

            if (_states.TryGetValue(r!, out RendererState? state))
            {
                state.CamStates.Clear();
                state.SlotsSynced = false;
            }
        }
    }

    private static void ClearAllCameraDynamicBuffersAndDirty()
    {
        for (int i = TrackedRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedRenderers[i].TryGetTarget(out DeferredDecalRenderer? r) || !IsUnityAlive(r))
            {
                TrackedRenderers.RemoveAt(i);
                continue;
            }

            try
            {
                Dictionary<Camera, DeferredDecalRenderer.CameraData>? cams = r!._cameras;
                if (cams == null)
                    continue;

                foreach (KeyValuePair<Camera, DeferredDecalRenderer.CameraData> kv in cams)
                {
                    DeferredDecalRenderer.CameraData? camData = kv.Value;
                    if (camData == null)
                        continue;

                    if (IsCmdBufAlive(camData.DynamicDecalsBuffer) && camData.DynamicDecalsBuffer.sizeInBytes > 0)
                        camData.DynamicDecalsBuffer.Clear();
                    camData.IsDynamicBufferDirty = true;
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[DynamicDecalOpt] Error clearing camera dynamic decal buffers: {ex.Message}");
            }
        }
    }

    private static void ReclaimFallbackVanillaClones(bool restoreBaseMaterial)
    {
        if (FallbackVanillaClones.Count == 0)
            return;

        for (int i = 0; i < FallbackVanillaClones.Count; i++)
        {
            FallbackCloneRecord rec = FallbackVanillaClones[i];
            if (restoreBaseMaterial
                && rec.DecalRef.TryGetTarget(out DynamicDeferredDecalRenderer? decal)
                && IsUnityAlive(decal)
                && ReferenceEquals(decal!.DecalMaterial, rec.ClonedMaterial)
                && IsUnityAlive(rec.BaseMaterial))
            {
                decal.DecalMaterial = rec.BaseMaterial;
            }

            if (IsUnityAlive(rec.ClonedMaterial))
            {
                try
                {
                    if (Application.isPlaying)
                        UnityEngine.Object.Destroy(rec.ClonedMaterial);
                    else
                        UnityEngine.Object.DestroyImmediate(rec.ClonedMaterial);
                }
                catch { }
            }
        }

        FallbackVanillaClones.Clear();
    }

    private static void MarkAllCamerasDirtyForVanillaRestore(bool materializeTiledClones)
    {
        if (materializeTiledClones)
        {
            ClearAllCameraDynamicBuffersAndDirty();
            ReclaimFallbackVanillaClones(restoreBaseMaterial: true);
        }

        for (int i = TrackedRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedRenderers[i].TryGetTarget(out DeferredDecalRenderer? r) || !IsUnityAlive(r))
            {
                TrackedRenderers.RemoveAt(i);
                continue;
            }

            if (_states.TryGetValue(r!, out RendererState? state))
            {
                if (materializeTiledClones && r!._dynamicDecals != null && TiledUvByDecalId.Count > 0)
                {
                    // Vanilla DrawDynamicDecals draws without MaterialPropertyBlock, so materialize
                    // tracked temporary clones for active tiled decals (using authoritative TiledUvByDecalId)
                    // to preserve cropped tile UVs during live toggle OFF, and reclaim cleanly on toggle back ON or teardown.
                    List<DynamicDeferredDecalRenderer> decals = r._dynamicDecals;
                    for (int s = 0; s < decals.Count; s++)
                    {
                        DynamicDeferredDecalRenderer? decal = decals[s];
                        if (!IsUnityAlive(decal) || !decal!.enabled || !IsUnityAlive(decal.DecalMaterial))
                            continue;

                        if (!TiledUvByDecalId.TryGetValue(decal.GetInstanceID(), out Vector4 uv))
                            continue;

                        try
                        {
                            Material baseMat = decal.DecalMaterial;
                            Material clone = new Material(baseMat);
                            clone.SetVector(_uvStartEndId, uv);
                            decal.DecalMaterial = clone;
                            FallbackVanillaClones.Add(new FallbackCloneRecord(decal, baseMat, clone));
                        }
                        catch (Exception ex)
                        {
                            _log?.LogWarning($"[DynamicDecalOpt] Failed materializing fallback tiled decal clone: {ex.Message}");
                        }
                    }
                }

                state.Slots = Array.Empty<DecalSlot>();
                state.ActiveHighWater = 0;
                state.CamStates.Clear();
                state.SlotsSynced = false;
            }

            try
            {
                Dictionary<Camera, DeferredDecalRenderer.CameraData>? cams = r!._cameras;
                if (cams != null)
                {
                    foreach (KeyValuePair<Camera, DeferredDecalRenderer.CameraData> kv in cams)
                    {
                        if (kv.Value != null)
                        {
                            kv.Value.IsDynamicBufferDirty = true;
                            kv.Value.IsStaticBufferDirty = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[DynamicDecalOpt] Error restoring camera dirty flags: {ex.Message}");
            }
        }
    }

    private static void SyncSlotsFromRenderer(DeferredDecalRenderer renderer, RendererState state)
    {
        List<DynamicDeferredDecalRenderer>? decals = renderer._dynamicDecals;
        int count = decals != null ? decals.Count : 0;
        if (state.Slots.Length != count)
            state.Slots = count > 0 ? new DecalSlot[count] : Array.Empty<DecalSlot>();

        int highWater = 0;
        for (int i = 0; i < count; i++)
        {
            DynamicDeferredDecalRenderer? d = decals![i];
            if (!IsUnityAlive(d))
            {
                state.Slots[i] = default;
                continue;
            }

            // Never mutate CullingGroupSphereIndex: vanilla SetMaxDynamicDecals does not resize
            // _dynamicDecalsBoundingSpheres, so keeping vanilla's 0 index avoids OOB writes in
            // GetDynamicDecal and native CullingGroup.GetDistance crashes on live toggle OFF.
            if (!d!.enabled)
            {
                state.Slots[i].Active = false;
                continue;
            }

            PopulateSlotFromDecal(d, ref state.Slots[i]);
            highWater = i + 1;
        }

        state.ActiveHighWater = highWater;
        state.DecalsGeneration++;
        state.SlotsSynced = true;
    }

    private static void PopulateSlotFromDecal(DynamicDeferredDecalRenderer decal, ref DecalSlot slot)
    {
        Transform tr = decal.transform;
        Vector3 pos = tr.position;
        Vector3 scale = tr.lossyScale;

        slot.Position = pos;
        slot.Radius = DynamicDecalMath.ComputeCubeBoundingRadius(scale.x, scale.y, scale.z);
        slot.ModelMatrix = tr.localToWorldMatrix;
        slot.Active = decal.enabled;

        if (TiledUvByDecalId.TryGetValue(decal.GetInstanceID(), out Vector4 uv))
        {
            slot.UvStartEnd = uv;
            slot.HasUvOverride = true;
        }
        else
        {
            slot.UvStartEnd = default;
            slot.HasUvOverride = false;
        }
    }

    // =========================================================================
    // 1. DynamicDeferredDecalRenderer.Init: eliminate permanent Material leak
    // =========================================================================

    private static bool DynamicDecalInitPrefix(
        DynamicDeferredDecalRenderer __instance,
        Material mat,
        Vector4 uvStartEnd,
        bool tiled,
        int cullingGroupIndex,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsUnityAlive(__instance))
            return true;

        int id = __instance.GetInstanceID();
        if (!IsFeatureActive() || mat == null)
        {
            // Clear any prior cached tiled UV override whenever vanilla Init runs (e.g. while
            // toggled OFF), so toggling back ON never reapplies stale UVs to an overwritten slot.
            TiledUvByDecalId.Remove(id);
            return true;
        }

        try
        {
            __instance.DecalMaterial = mat;
            __instance.CullingGroupSphereIndex = cullingGroupIndex;

            if (tiled)
            {
                TiledUvByDecalId[id] = uvStartEnd;
                MaterialClonesAvoided++;
            }
            else
            {
                TiledUvByDecalId.Remove(id);
                mat.SetVector(_uvStartEndId, uvStartEnd);
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DynamicDeferredDecalRenderer.Init");
            return true;
        }
    }

    // =========================================================================
    // 2. Lifecycle & slot tracking postfixes
    // =========================================================================

    private static void CreateDynamicDecalsPostfix(DeferredDecalRenderer __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            RendererState state = GetOrTrackState(__instance);
            state.CamStates.Clear();
            SyncSlotsFromRenderer(__instance, state);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DeferredDecalRenderer.CreateDynamicDecals");
        }
    }

    private static void GetDynamicDecalPostfix(DeferredDecalRenderer __instance, bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            List<DynamicDeferredDecalRenderer>? decals = __instance._dynamicDecals;
            if (decals == null || decals.Count == 0)
                return;

            RendererState state = GetOrTrackState(__instance);
            if (!state.SlotsSynced || state.Slots.Length != decals.Count)
            {
                SyncSlotsFromRenderer(__instance, state);
                return;
            }

            int ringLen = (__instance._maxDynamicDecals > 0 && __instance._maxDynamicDecals <= decals.Count)
                ? __instance._maxDynamicDecals
                : decals.Count;
            int slotIdx = DynamicDecalMath.ResolveLastWrittenSlotIndex(__instance._currentDynamicDecalIndex, ringLen);
            if (slotIdx < 0 || slotIdx >= decals.Count)
                return;

            DynamicDeferredDecalRenderer? decal = decals[slotIdx];
            if (!IsUnityAlive(decal))
                return;

            PopulateSlotFromDecal(decal!, ref state.Slots[slotIdx]);
            if (slotIdx + 1 > state.ActiveHighWater)
                state.ActiveHighWater = slotIdx + 1;
            state.DecalsGeneration++;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DeferredDecalRenderer.GetDynamicDecal");
        }
    }

    private static void DestroyDynamicDecalsPrefix(DeferredDecalRenderer __instance)
    {
        if (ReferenceEquals(__instance, null) || !IsUnityAlive(__instance))
            return;

        List<DynamicDeferredDecalRenderer>? decals = __instance._dynamicDecals;
        if (decals == null || decals.Count == 0)
            return;

        for (int i = 0; i < decals.Count; i++)
        {
            DynamicDeferredDecalRenderer? d = decals[i];
            if (!ReferenceEquals(d, null))
                TiledUvByDecalId.Remove(d.GetInstanceID());
        }
    }

    private static void ResetRendererStatePostfix(DeferredDecalRenderer __instance)
    {
        if (ReferenceEquals(__instance, null))
            return;

        if (_states.TryGetValue(__instance, out RendererState? state))
        {
            state.Slots = Array.Empty<DecalSlot>();
            state.ActiveHighWater = 0;
            state.DecalsGeneration++;
            state.SlotsSynced = false;
            state.CamStates.Clear();
        }
    }

    private static void ClearCamDataPostfix(DeferredDecalRenderer __instance)
    {
        if (ReferenceEquals(__instance, null))
            return;

        if (_states.TryGetValue(__instance, out RendererState? state))
            state.CamStates.Clear();
    }

    // =========================================================================
    // 3. Fast Update() over active high-water slots only
    // =========================================================================

    private static bool UpdatePrefix(DeferredDecalRenderer __instance, bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            List<DynamicDeferredDecalRenderer>? decals = __instance._dynamicDecals;
            if (decals == null || decals.Count == 0)
                return false;

            RendererState state = GetOrTrackState(__instance);
            if (!state.SlotsSynced || state.Slots.Length != decals.Count)
                SyncSlotsFromRenderer(__instance, state);

            int limit = state.ActiveHighWater;
            if (limit <= 0)
                return false;

            if (limit > decals.Count)
                limit = decals.Count;

            DecalSlot[] slots = state.Slots;
            bool anyChanged = false;

            for (int i = 0; i < limit; i++)
            {
                if (!slots[i].Active)
                    continue;

                DynamicDeferredDecalRenderer? d = decals[i];
                if (!IsUnityAlive(d) || !d!.enabled)
                {
                    slots[i].Active = false;
                    anyChanged = true;
                    continue;
                }

                if (d.ManualUpdate())
                {
                    Transform tr = d.transform;
                    Vector3 scale = tr.lossyScale;
                    slots[i].Position = tr.position;
                    slots[i].Radius = DynamicDecalMath.ComputeCubeBoundingRadius(scale.x, scale.y, scale.z);
                    slots[i].ModelMatrix = tr.localToWorldMatrix;
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                state.DecalsGeneration++;
                __instance.MakeDynamicBufferDirty();
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DeferredDecalRenderer.Update");
            return true;
        }
    }

    // =========================================================================
    // 4. Static decal coalesced vertex uploads + empty GBuffer2 blit skip
    // =========================================================================

    private static bool PasteProjectorPrefix(
        DeferredDecalRenderer.ManagedMesh __instance,
        int startvIndex,
        Vector3[] newDecalVerts,
        Vector4[] newDecalTangents,
        Vector3[] newDecalNormals,
        Vector4[] decalUv0Right,
        Vector4[] decalUv1Up,
        Vector4[] decalUv2Fwd,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || __instance == null)
            return true;

        try
        {
            Vector3[] verts = __instance.Vertices;
            Vector4[] tangents = __instance.Tangents;
            Vector3[] normals = __instance.Normals;
            List<Vector4> uvs0 = __instance.Uvs0;
            List<Vector4> uvs1 = __instance.Uvs1;
            List<Vector4> uvs2 = __instance.Uvs2;

            int endvIndex = startvIndex + 24;
            if (verts == null || tangents == null || normals == null
                || uvs0 == null || uvs1 == null || uvs2 == null
                || newDecalVerts == null || newDecalTangents == null || newDecalNormals == null
                || decalUv0Right == null || decalUv1Up == null || decalUv2Fwd == null
                || newDecalVerts.Length < 24 || newDecalTangents.Length < 24 || newDecalNormals.Length < 24
                || decalUv0Right.Length < 24 || decalUv1Up.Length < 24 || decalUv2Fwd.Length < 24
                || startvIndex < 0
                || endvIndex > verts.Length || endvIndex > tangents.Length || endvIndex > normals.Length
                || endvIndex > uvs0.Count || endvIndex > uvs1.Count || endvIndex > uvs2.Count)
            {
                return true;
            }

            for (int j = 0; j < 24; j++)
            {
                int dst = startvIndex + j;
                verts[dst] = newDecalVerts[j];
                tangents[dst] = newDecalTangents[j];
                normals[dst] = newDecalNormals[j];
                uvs0[dst] = decalUv0Right[j];
                uvs1[dst] = decalUv1Up[j];
                uvs2[dst] = decalUv2Fwd[j];
            }

            if (!DirtyStaticMeshes.Add(__instance))
                StaticMeshUploadsCoalesced++;

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "ManagedMesh.PasteProjectorIntoMiddle");
            return true;
        }
    }

    private static void ManagedMeshDisposePrefix(DeferredDecalRenderer.ManagedMesh __instance)
    {
        if (__instance != null)
            DirtyStaticMeshes.Remove(__instance);
    }

    private static void FlushDirtyStaticMeshesSafe()
    {
        if (DirtyStaticMeshes.Count == 0)
            return;

        DirtyStaticFlushScratch.Clear();
        foreach (DeferredDecalRenderer.ManagedMesh mesh in DirtyStaticMeshes)
            DirtyStaticFlushScratch.Add(mesh);
        DirtyStaticMeshes.Clear();

        for (int i = 0; i < DirtyStaticFlushScratch.Count; i++)
        {
            DeferredDecalRenderer.ManagedMesh mesh = DirtyStaticFlushScratch[i];
            if (mesh != null && IsUnityAlive(mesh.Mesh))
            {
                try
                {
                    mesh.UpdateInnerMesh();
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[DynamicDecalOpt] FlushDirtyStaticMeshes failed: {ex.Message}");
                }
            }
        }

        DirtyStaticFlushScratch.Clear();
    }

    private static void OnPreCullPrefix()
    {
        if (!IsFeatureActive())
            return;

        // Flush unconditionally even if another mod (e.g. DERP Tier 3) skips MainCamera's OnPreCull
        // so queued static mesh uploads never linger across frames.
        if (DirtyStaticMeshes.Count > 0)
            FlushDirtyStaticMeshesSafe();
    }

    private static void OnPreCullPostfix(DeferredDecalRenderer __instance, Camera currentCamera)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || !IsUnityAlive(currentCamera))
            return;

        try
        {
            // Skip vanilla's fullscreen GBuffer2 normal copy blit when 0 static decals exist.
            Dictionary<Material, DeferredDecalRenderer.ManagedMesh>? meshes = __instance._meshesDict;
            if (meshes != null && meshes.Count == 0
                && __instance._cameras != null
                && __instance._cameras.TryGetValue(currentCamera, out DeferredDecalRenderer.CameraData? camData)
                && camData != null
                && IsCmdBufAlive(camData.StaticDecalsBuffer)
                && camData.StaticDecalsBuffer.sizeInBytes > 0)
            {
                camData.StaticDecalsBuffer.Clear();
                EmptyNormalBlitsSkipped++;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DeferredDecalRenderer.OnPreCullCameraRender");
        }
    }

    // =========================================================================
    // 5. Dynamic decal frustum + distance culling in OnPreCameraRender
    // =========================================================================

    private static bool OnPreCameraRenderPrefix(
        DeferredDecalRenderer __instance,
        Camera currentCamera,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance) || !IsUnityAlive(currentCamera))
            return true;

        try
        {
            if (!__instance.CanBeRendered(currentCamera))
                return false;

            Dictionary<Camera, DeferredDecalRenderer.CameraData>? cams = __instance._cameras;
            if (cams == null
                || !cams.TryGetValue(currentCamera, out DeferredDecalRenderer.CameraData? camData)
                || camData == null
                || !IsCmdBufAlive(camData.DynamicDecalsBuffer))
            {
                return true;
            }

            CommandBuffer dynBuf = camData.DynamicDecalsBuffer;
            RendererState state = GetOrTrackState(__instance);
            List<DynamicDeferredDecalRenderer>? decals = __instance._dynamicDecals;
            int decalCount = decals != null ? decals.Count : 0;

            if (!state.SlotsSynced || state.Slots.Length != decalCount)
                SyncSlotsFromRenderer(__instance, state);

            int camId = currentCamera.GetInstanceID();
            if (!state.CamStates.TryGetValue(camId, out CamDynamicState? camState)
                || !camState.CamRef.TryGetTarget(out Camera? cachedCam)
                || !ReferenceEquals(cachedCam, currentCamera))
            {
                camState = new CamDynamicState(currentCamera);
                state.CamStates[camId] = camState;
            }

            // Fast exit when no dynamic decals have been spawned yet.
            int activeLimit = state.ActiveHighWater;
            if (activeLimit <= 0 || decalCount == 0 || !IsUnityAlive(__instance._cube))
            {
                if (dynBuf.sizeInBytes > 0)
                {
                    dynBuf.Clear();
                    EmptyNormalBlitsSkipped++;
                }
                camData.IsDynamicBufferDirty = false;
                camState.LastVisibleCount = 0;
                camState.LastDecalsGen = state.DecalsGeneration;
                camState.BufferPopulated = true;
                return false;
            }

            Transform camTr = currentCamera.transform;
            Vector3 camPos = camTr.position;
            Vector3 camFwd = camTr.forward;
            Vector3 camUp = camTr.up;
            float camFov = currentCamera.fieldOfView;
            float camAspect = currentCamera.aspect;
            bool allowHdr = currentCamera.allowHDR;
            bool forceDirty = camData.IsDynamicBufferDirty
                || __instance._updateBuffersInNewCamera
                || (camState.BufferPopulated && camState.LastAllowHdr != allowHdr);
            bool bufferValid = camState.BufferPopulated && (camState.LastVisibleCount == 0 || dynBuf.sizeInBytes > 0);

            if (DynamicDecalMath.ShouldSkipCameraScan(
                forceDirty,
                state.DecalsGeneration,
                camState.LastDecalsGen,
                bufferValid,
                camPos.x, camPos.y, camPos.z,
                camState.LastCamPos.x, camState.LastCamPos.y, camState.LastCamPos.z,
                camFwd.x, camFwd.y, camFwd.z,
                camState.LastCamFwd.x, camState.LastCamFwd.y, camState.LastCamFwd.z,
                camUp.x, camUp.y, camUp.z,
                camState.LastCamUp.x, camState.LastCamUp.y, camState.LastCamUp.z,
                camFov, camState.LastCamFov,
                camAspect, camState.LastCamAspect))
            {
                DynamicRebuildsSkipped++;
                return false;
            }

            bool isOptic = currentCamera.CompareTag("OpticCamera");
            float effectiveCullDist = DynamicDecalMath.ComputeEffectiveCullDistance(
                __instance._cullDistance,
                isOptic,
                camFov);

            GeometryUtility.CalculateFrustumPlanes(currentCamera, FrustumPlanes);
            for (int p = 0; p < 6; p++)
            {
                Vector3 n = FrustumPlanes[p].normal;
                int baseIdx = p * 4;
                PackedPlanes24[baseIdx] = n.x;
                PackedPlanes24[baseIdx + 1] = n.y;
                PackedPlanes24[baseIdx + 2] = n.z;
                PackedPlanes24[baseIdx + 3] = FrustumPlanes[p].distance;
            }

            if (_visibleScratch.Length < activeLimit)
                _visibleScratch = new int[Math.Max(activeLimit, _visibleScratch.Length * 2)];

            int visCount = 0;
            int activeChecked = 0;
            DecalSlot[] slots = state.Slots;
            if (activeLimit > decals!.Count)
                activeLimit = decals.Count;

            for (int i = 0; i < activeLimit; i++)
            {
                if (!slots[i].Active)
                    continue;

                activeChecked++;
                Vector3 pos = slots[i].Position;
                if (DynamicDecalMath.IsSphereVisible(
                    pos.x, pos.y, pos.z,
                    slots[i].Radius,
                    camPos.x, camPos.y, camPos.z,
                    effectiveCullDist,
                    PackedPlanes24))
                {
                    _visibleScratch[visCount++] = i;
                }
            }

            DynamicDecalsCulledTotal += (activeChecked - visCount);
            DynamicDecalsDrawnTotal += visCount;

            camState.LastCamPos = camPos;
            camState.LastCamFwd = camFwd;
            camState.LastCamUp = camUp;
            camState.LastCamFov = camFov;
            camState.LastCamAspect = camAspect;
            camState.LastAllowHdr = allowHdr;
            camData.IsDynamicBufferDirty = false;

            // Zero visible decals -> keep buffer empty, skip fullscreen GBuffer2 normal copy!
            if (visCount == 0)
            {
                if (dynBuf.sizeInBytes > 0)
                {
                    dynBuf.Clear();
                    EmptyNormalBlitsSkipped++;
                }
                else if (forceDirty)
                {
                    EmptyNormalBlitsSkipped++;
                }
                camState.LastVisibleCount = 0;
                camState.LastDecalsGen = state.DecalsGeneration;
                camState.BufferPopulated = true;
                return false;
            }

            // Same visible set and no decal transforms changed -> skip CommandBuffer rebuild!
            if (!forceDirty
                && bufferValid
                && camState.LastDecalsGen == state.DecalsGeneration
                && DynamicDecalMath.VisibleSetsEqual(_visibleScratch, visCount, camState.LastVisibleIndices, camState.LastVisibleCount))
            {
                DynamicRebuildsSkipped++;
                return false;
            }

            // Record only visible dynamic decals.
            Mesh cube = __instance._cube;
            int normalsId = __instance._normalsId;
            MaterialPropertyBlock mpb = _sharedMpb ??= new MaterialPropertyBlock();

            dynBuf.Clear();
            dynBuf.GetTemporaryRT(normalsId, -1, -1);
            dynBuf.Blit(BuiltinRenderTextureType.GBuffer2, normalsId);
            dynBuf.SetRenderTarget(allowHdr ? Mrt4Hdr : Mrt4Ldr, BuiltinRenderTextureType.CameraTarget);

            int drawn = 0;
            for (int k = 0; k < visCount; k++)
            {
                int idx = _visibleScratch[k];
                DynamicDeferredDecalRenderer? decal = decals[idx];
                if (!IsUnityAlive(decal) || !decal!.enabled)
                {
                    slots[idx].Active = false;
                    state.DecalsGeneration++;
                    continue;
                }

                Material? mat = decal.DecalMaterial;
                if (!IsUnityAlive(mat))
                    continue;

                if (slots[idx].HasUvOverride)
                {
                    mpb.SetVector(_uvStartEndId, slots[idx].UvStartEnd);
                    dynBuf.DrawMesh(cube, slots[idx].ModelMatrix, mat, 0, -1, mpb);
                }
                else
                {
                    dynBuf.DrawMesh(cube, slots[idx].ModelMatrix, mat);
                }
                _visibleScratch[drawn++] = idx;
            }

            if (drawn == 0)
            {
                dynBuf.Clear();
                EmptyNormalBlitsSkipped++;
                camState.LastVisibleCount = 0;
            }
            else
            {
                dynBuf.ReleaseTemporaryRT(normalsId);
                camState.CopyVisibleIndices(_visibleScratch, drawn);
            }

            camState.LastDecalsGen = state.DecalsGeneration;
            camState.BufferPopulated = true;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeDeferredDecals, ex, "DeferredDecalRenderer.OnPreCameraRender");
            return true;
        }
    }
}
