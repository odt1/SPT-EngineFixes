using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT;
using EFT.CameraControl;
using EFT.Impostors;
using EFT.Interactive;
using EFT.MovingPlatforms;
using EFT.NextObservedPlayer;
using EFT.SynchronizableObjects;
using EFT.Vehicle;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Koenigz.PerfectCulling.EFT;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace EngineFixes.Systems;

/// <summary>
/// Shrinks Unity's RendererScene and LODGroupManager by disabling static ShadowsOnly shadow-caster
/// proxies that cannot cast a realtime shadow (excluded dead layers like Layer 21 CullingMask,
/// distant proxies beyond QualitySettings.shadowDistance + margin, and optional tiny proxies below
/// ShadowProxyMinSize). Also gates DistantShadow's 68k-object depth loop while the sun and camera
/// remain still after warmup, preserving active blend fade and clean RT clearing.
///
/// Why Renderer.enabled = false instead of shadowCastingMode = Off or forceRenderingOff = true:
/// ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel and CullDynamicObjectsJob scan every
/// entry in RendererScene::m_SceneNodes linearly; Renderer::SetEnabled(false) physically removes the
/// SceneNode from m_SceneNodes.
/// </summary>
internal static class ShadowCasterCuller
{
    private const float CellSize = 16f;

    // Stationary idle gate: skip walking all spatial cells when every cell has settled,
    // shadowDistance hasn't changed, and the camera moved less than 1 m (vs 15 m cushion / 10 m hysteresis).
    private const float CellRescanMoveSqr = 1.0f;

    // Core shadow-receiving world layers: ShadowsOnly proxies cast onto these via Light.cullingMask
    // regardless of which layer the proxy itself resides on (e.g. Layer 21 CullingMask).
    private static readonly string[] ShadowReceivingWorldLayers =
    {
        "Default",
        "Terrain",
        "HighPolyCollider",
        "Foliage",
        "Grass",
        "Water",
    };

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();

    private static ManualLogSource? _log;
    private static bool _initialized;

    // Dead-layer ShadowsOnly renderers (layer excluded from every directional and shadow-casting
    // light in the level scene, e.g. Layer 21 CullingMask on Streets).
    private static MeshRenderer[] _deadRenderers = Array.Empty<MeshRenderer>();
    private static bool[] _deadDisabled = Array.Empty<bool>();
    private static int _deadCursor;
    private static bool _deadAllDisabled = true;
    private static LODGroup[] _deadLodGroups = Array.Empty<LODGroup>();
    private static bool[] _deadLodDisabled = Array.Empty<bool>();
    private static int _deadLodCursor;

    // Spatial cells of static non-PerfectCulling ShadowsOnly MeshRenderers.
    private static MeshRenderer[] _renderers = Array.Empty<MeshRenderer>();
    private static float[] _rendSize = Array.Empty<float>();
    private static int[] _rendCell = Array.Empty<int>();
    // 0 = active (not disabled by us), 1 = disabled by distance cell, 2 = disabled by tiny-prop cutoff.
    private static byte[] _rendState = Array.Empty<byte>();

    private static int[] _cellStart = Array.Empty<int>();
    private static Vector3[] _cellCenter = Array.Empty<Vector3>();
    private static float[] _cellRadius = Array.Empty<float>();
    private static bool[] _cellLocalOnly = Array.Empty<bool>();
    private static bool[] _cellWantOff = Array.Empty<bool>();
    private static int[] _cellDisableProgress = Array.Empty<int>();
    private static bool[] _cellAllDisabled = Array.Empty<bool>();

    // Pure-ShadowsOnly LODGroups whose renderers all belong to a single spatial cell (plus
    // optionally dead-layer renderers). Disabled only after every renderer in their cell is off
    // (and dead-layer pruning finished cleanly), and re-enabled right after their renderers turn back on.
    private static LODGroup[] _cellLodGroups = Array.Empty<LODGroup>();
    private static bool[] _cellLodDisabled = Array.Empty<bool>();
    private static int[] _cellLodStart = Array.Empty<int>();
    private static int[] _cellLodProgress = Array.Empty<int>();

    private static IEnumerator<bool>? _build;
    private static bool _built;
    private static float _raidStartUnscaled = -1f;
    private static float _buildScheduleAnchorUnscaled = -1f;
    private static float _buildAt = -1f;
    private static float _forceBuildAt = -1f;
    private static bool _initialDrainDone;
    private static DistantShadow? _distantShadow;
    private static bool _distantShadowSearched;
    private static Camera? _camera;
    // Sampled in Tick() (Plugin.Update) before any Camera.onPreCull temporary overrides (e.g. DERP
    // DisableExternalShadows setting shadowDistance = 0 on MainCamera while keeping it on OpticCamera).
    private static float _updateShadowDistance;

    private static float _lastMinSize;
    private static bool _tinyDirty;
    private static int _tinyCursor;
    private static int _tinyDisabledCount;
    private static bool _cellsNeedPass = true;
    private static bool _hasLastStep;
    private static Vector3 _lastStepEye;
    private static float _lastKeepDist = -1f;

    // Active-camera / multi-camera compatibility state (cleared in Clear(); zero Unity refs).
    private static int _managedLayerMask;
    private static int _lastStepFrame = -1;
    private static readonly CameraCullTracker CameraTracker = new("ShadowCasterCuller");

    public static int ManagedRenderers, DeadLayerRenderers, LocalOnlyRenderers, ManagedLodGroups;
    public static int DisabledRenderers, DisabledLodGroups;
    public static bool DistantShadowPaused => DistantShadowIdleGate.IsPaused;
    public static bool IsWarmingUp => _initialized && RuntimeGate.InRaid && IsCullEnabled() && (!_built || !_initialDrainDone);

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
    private static bool IsCullEnabled()
    {
        return RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.CullShadowProxies);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdleGateEnabled()
    {
        return RuntimeGate.InRaid
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.PauseIdleDistantShadows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CullerWarmupMode GetWarmupMode()
    {
        return Settings.CullerWarmupMode != null ? Settings.CullerWarmupMode.Value : CullerWarmupMode.Aggressive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CullerWarmupProfile GetWarmupProfile()
    {
        return CullerBuildPolicy.GetWarmupProfile(GetWarmupMode());
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;

        MethodInfo? mInvalidate = AccessTools.Method(typeof(DistantShadow), nameof(DistantShadow.InvalidateRenderers));
        if (mInvalidate != null)
        {
            harmony.Patch(mInvalidate, prefix: new HarmonyMethod(typeof(ShadowCasterCuller), nameof(InvalidateRenderersPrefix)));
        }
        else
        {
            log.LogWarning("[ShadowCasterCuller] DistantShadow.InvalidateRenderers not found.");
        }

        Camera.onPreCull += PreCull;
        DistantShadowIdleGate.Init(harmony, log);
        _initialized = true;
    }

    public static void OnRaidStart()
    {
        Clear();
        _raidStartUnscaled = Time.unscaledTime;
        if (IsCullEnabled())
        {
            _buildScheduleAnchorUnscaled = _raidStartUnscaled;
            CullerWarmupProfile profile = GetWarmupProfile();
            _buildAt = _buildScheduleAnchorUnscaled + profile.BuildDelaySeconds;
            _forceBuildAt = _buildScheduleAnchorUnscaled + profile.ShadowBuildForceCapSeconds;
        }
    }

    public static void OnRaidEnd()
    {
        Clear();
    }

    public static bool NeedsSharedLodGroups()
    {
        return _initialized && RuntimeGate.InRaid && IsCullEnabled() && !_built && _build == null;
    }

    public static void Apply()
    {
        if (!IsCullEnabled())
        {
            if (_build != null)
            {
                _build.Dispose();
                _build = null;
            }
            if (!_built)
            {
                _buildScheduleAnchorUnscaled = -1f;
                _buildAt = -1f;
                _forceBuildAt = -1f;
            }
            CullerBuildCache.Clear();
            if (DisabledRenderers > 0 || DisabledLodGroups > 0)
                ShowAll();
        }
        else if (_built)
        {
            _cellsNeedPass = true;
            _hasLastStep = false;
            _lastStepFrame = -1;
        }
        else if (RuntimeGate.InRaid && _build == null)
        {
            if (_buildScheduleAnchorUnscaled < 0f)
                _buildScheduleAnchorUnscaled = Time.unscaledTime;
            CullerWarmupProfile profile = GetWarmupProfile();
            _buildAt = _buildScheduleAnchorUnscaled + profile.BuildDelaySeconds;
            _forceBuildAt = _buildScheduleAnchorUnscaled + profile.ShadowBuildForceCapSeconds;
        }
    }

    public static void Shutdown()
    {
        if (_initialized)
        {
            Camera.onPreCull -= PreCull;
            DistantShadowIdleGate.Shutdown();
        }

        Clear();
        _initialized = false;
    }

    /// <summary>
    /// Called from Plugin.Update while in raid: samples un-overridden shadowDistance, waits for
    /// DistantShadow's one-shot InvalidateRenderers() scan to finish, then builds in time-sliced passes
    /// governed by Settings.CullerWarmupMode.
    /// </summary>
    public static void Tick()
    {
        if (!_initialized)
            return;

        CullerBuildCache.ExpireIfStale(Time.unscaledTime);

        float rawShadow = QualitySettings.shadowDistance;
        if (float.IsFinite(rawShadow))
            _updateShadowDistance = rawShadow;

        if (!RuntimeGate.InRaid || !IsCullEnabled())
        {
            if (DisabledRenderers > 0 || DisabledLodGroups > 0)
                ShowAll();
            return;
        }

        if (_built) return;
        float nowUnscaled = Time.unscaledTime;
        if (_buildAt < 0f || _buildScheduleAnchorUnscaled < 0f)
        {
            if (_raidStartUnscaled < 0f) _raidStartUnscaled = nowUnscaled;
            _buildScheduleAnchorUnscaled = nowUnscaled;
            CullerWarmupProfile profile = GetWarmupProfile();
            _buildAt = nowUnscaled + profile.BuildDelaySeconds;
            _forceBuildAt = nowUnscaled + profile.ShadowBuildForceCapSeconds;
        }

        if (nowUnscaled < _buildAt) return;

        if (_build == null)
        {
            // Serialize behind StaticLodCuller so the two spatial builders never stack scans
            // on the same frame and StaticLodCuller can hand off its active LODGroup[] scan.
            if (CullerBuildPolicy.ShouldDeferShadowBuild(
                StaticLodCuller.IsBuilding,
                StaticLodCuller.IsPendingBuild,
                nowUnscaled,
                _forceBuildAt))
            {
                return;
            }

            if (!IsUnityAlive(_distantShadow))
            {
                _distantShadow = DistantShadowIdleGate.ObservedInstance;
                if (!IsUnityAlive(_distantShadow) && !DistantShadowIdleGate.IsHookInstalled && !_distantShadowSearched)
                {
                    _distantShadowSearched = true;
                    DistantShadow[] found = UnityEngine.Object.FindObjectsByType<DistantShadow>(FindObjectsSortMode.None);
                    if (found.Length > 0) _distantShadow = found[0];
                }
            }

            if (IsUnityAlive(_distantShadow) && _distantShadow!.isActiveAndEnabled
                && _distantShadow.InvalidateRenderersOnNextUpdate && nowUnscaled < _forceBuildAt)
                return;

            _build = Build();
        }

        try
        {
            if (!_build.MoveNext())
            {
                _build.Dispose();
                _build = null;
                _built = true;
                if (ManagedRenderers == 0)
                    _initialDrainDone = true;
                _distantShadow = null;
                _lastMinSize = Math.Max(0f, Settings.ShadowProxyMinSize.Value);
                _tinyDirty = _lastMinSize > 0f;
                _tinyCursor = 0;
                _cellsNeedPass = true;
                _hasLastStep = false;
            }
        }
        catch (Exception ex)
        {
            _build?.Dispose();
            _build = null;
            Clear();
            RuntimeGate.Fail(Settings.CullShadowProxies, ex, "ShadowCasterCuller.Build");
        }
    }

    // Runs right before the active world camera culls so cells entering shadow range are re-enabled
    // unbudgeted before Unity builds this frame's shadow caster lists.
    private static void PreCull(Camera camera)
    {
        if (!_built || ManagedRenderers == 0 || !RuntimeGate.InRaid || !IsCullEnabled()) return;

        try
        {
            if (!IsUnityAlive(camera)) return;

            PreCullCameraAction action = CameraTracker.DecidePreCull(
                camera,
                _managedLayerMask,
                _log,
                out Camera? primaryCam,
                out _);

            if (action == PreCullCameraAction.Ignore)
                return;

            if (action == PreCullCameraAction.SuspendForMultiCamera)
            {
                if (DisabledRenderers > 0 || DisabledLodGroups > 0)
                    ShowAll();
                return;
            }

            int frame = Time.frameCount;
            Camera targetCam = action == PreCullCameraAction.EvaluatePrimary ? primaryCam! : camera;
            if (!ReferenceEquals(_camera, targetCam))
            {
                _camera = targetCam;
                _hasLastStep = false;
                _cellsNeedPass = true;
                _lastStepFrame = -1;
            }
            else if (_lastStepFrame == frame)
            {
                return;
            }

            CameraTracker.LogActiveMode(action, targetCam, _log);
            _lastStepFrame = frame;
            Step(targetCam);
        }
        catch (Exception ex)
        {
            ShowAll();
            RuntimeGate.Fail(Settings.CullShadowProxies, ex, "ShadowCasterCuller.PreCull");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConsumeDisableBudget(ref int budget, ref int disabledCount, ref long budgetStart, long budgetLimit)
    {
        if (disabledCount == 0)
            budgetStart = Stopwatch.GetTimestamp();
        disabledCount++;
        budget--;
        if (budget > 0 && (disabledCount & CullerBuildPolicy.DisableBudgetPollMask) == 0)
        {
            long elapsed = Stopwatch.GetTimestamp() - budgetStart;
            if (CullerBuildPolicy.ShouldStopDisableBudget(budget, disabledCount, elapsed, budgetLimit))
                budget = 0;
        }
    }

    private static void Step(Camera camera)
    {
        CullerWarmupProfile profile = GetWarmupProfile();
        int budget = _initialDrainDone ? profile.SteadyDisableBudget : profile.InitialDisableBudget;
        double budgetMs = _initialDrainDone ? profile.SteadyDisableBudgetMs : profile.InitialDisableBudgetMs;
        int disabledCount = 0;
        long budgetStart = 0;
        long budgetLimit = (long)(budgetMs * Stopwatch.Frequency / 1000.0);
        float minSize = Math.Max(0f, Settings.ShadowProxyMinSize.Value);
        if (Math.Abs(minSize - _lastMinSize) > 1e-4f)
        {
            _lastMinSize = minSize;
            _tinyDirty = true;
            _tinyCursor = 0;
        }

        // 1. One-shot budgeted prune of dead-layer renderers and pure dead-layer LODGroups.
        while (budget > 0 && _deadCursor < _deadRenderers.Length)
        {
            int i = _deadCursor++;
            MeshRenderer r = _deadRenderers[i];
            if (!_deadDisabled[i] && IsUnityAlive(r) && r.enabled)
            {
                if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                {
                    r.enabled = false;
                    _deadDisabled[i] = true;
                    DisabledRenderers++;
                    ConsumeDisableBudget(ref budget, ref disabledCount, ref budgetStart, budgetLimit);
                }
                else
                {
                    _deadAllDisabled = false;
                }
            }
        }

        bool deadDone = _deadCursor >= _deadRenderers.Length && _deadAllDisabled;
        while (deadDone && budget > 0 && _deadLodCursor < _deadLodGroups.Length)
        {
            int i = _deadLodCursor++;
            LODGroup g = _deadLodGroups[i];
            if (!_deadLodDisabled[i] && IsUnityAlive(g) && g.enabled)
            {
                g.enabled = false;
                _deadLodDisabled[i] = true;
                DisabledLodGroups++;
                ConsumeDisableBudget(ref budget, ref disabledCount, ref budgetStart, budgetLimit);
            }
        }

        // 2. Spherical distance culling per 16 m cell (view-independent: directional layers use
        //    sun shadowDistance + cushion; directional-excluded local-light layers use a tight
        //    local range independent of sun shadowDistance).
        Vector3 eye = camera.transform.position;
        float liveShadow = QualitySettings.shadowDistance;
        float shadowDistance = float.IsFinite(liveShadow)
            ? Math.Max(_updateShadowDistance, liveShadow)
            : _updateShadowDistance;
        float keepDist = ShadowCullMath.KeepDistance(shadowDistance);
        float hideDist = ShadowCullMath.HideDistance(keepDist);
        const float localKeepDist = ShadowCullMath.LocalOnlyKeepDistance;
        const float localHideDist = ShadowCullMath.LocalOnlyHideDistance;

        bool deadPending = _deadCursor < _deadRenderers.Length || (deadDone && _deadLodCursor < _deadLodGroups.Length);
        bool tinyPending = _tinyDirty || (minSize <= 0f && _tinyDisabledCount > 0);
        if (!_cellsNeedPass && !deadPending && _hasLastStep && Math.Abs(keepDist - _lastKeepDist) < 1e-4f)
        {
            float mdx = eye.x - _lastStepEye.x, mdy = eye.y - _lastStepEye.y, mdz = eye.z - _lastStepEye.z;
            if (mdx * mdx + mdy * mdy + mdz * mdz < CellRescanMoveSqr)
            {
                if (!tinyPending)
                {
                    if (_initialDrainDone) return;
                    goto CheckInitialDrain;
                }
                goto TinyPass;
            }
        }

        _lastStepEye = eye;
        _lastKeepDist = keepDist;
        _hasLastStep = true;
        bool anyPending = false;

        for (int c = 0; c < _cellWantOff.Length; c++)
        {
            Vector3 center = _cellCenter[c];
            float dx = center.x - eye.x, dy = center.y - eye.y, dz = center.z - eye.z;
            float distSqr = dx * dx + dy * dy + dz * dz;
            bool wasWantOff = _cellWantOff[c];
            bool localOnly = _cellLocalOnly[c];
            bool wantOff = ShadowCullMath.NextCellStateSqr(
                wasWantOff, distSqr, _cellRadius[c], localOnly ? localKeepDist : keepDist, localOnly ? localHideDist : hideDist);
            _cellWantOff[c] = wantOff;

            int start = _cellStart[c], end = _cellStart[c + 1], count = end - start;
            int lodStart = _cellLodStart[c], lodEnd = _cellLodStart[c + 1], lodCount = lodEnd - lodStart;

            if (!wantOff)
            {
                // Approaching or shadow distance increased: restore unbudgeted BEFORE Unity culls.
                int progress = _cellDisableProgress[c];
                if (progress > 0)
                {
                    int limit = start + progress;
                    for (int i = start; i < limit; i++)
                    {
                        if (_rendState[i] != 1) continue;
                        if (ShadowCullMath.IsTinyProp(_rendSize[i], minSize))
                        {
                            _rendState[i] = 2;
                            _tinyDisabledCount++;
                        }
                        else
                        {
                            MeshRenderer r = _renderers[i];
                            if (IsUnityAlive(r)) r.enabled = true;
                            _rendState[i] = 0;
                            DisabledRenderers--;
                        }
                    }

                    _cellDisableProgress[c] = 0;
                    _cellAllDisabled[c] = true;
                }

                // If a partially-disabled cell returned to active range while ShadowProxyMinSize > 0,
                // rewind the tiny-prop scan so unvisited renderers in [start + progress, end) are checked.
                if (minSize > 0f && wasWantOff && progress < count)
                {
                    _tinyDirty = true;
                    int resumeAt = start + progress;
                    if (resumeAt < _tinyCursor) _tinyCursor = resumeAt;
                }

                // Re-enable pure-ShadowsOnly LODGroups AFTER their renderers so RegisterCachedRenderers
                // re-binds every active SceneNode's lodGroup and lodMask cleanly.
                int lodProgress = _cellLodProgress[c];
                if (lodProgress > 0)
                {
                    int lodLimit = lodStart + lodProgress;
                    for (int k = lodStart; k < lodLimit; k++)
                    {
                        if (!_cellLodDisabled[k]) continue;
                        LODGroup g = _cellLodGroups[k];
                        if (IsUnityAlive(g)) g.enabled = true;
                        _cellLodDisabled[k] = false;
                        DisabledLodGroups--;
                    }

                    _cellLodProgress[c] = 0;
                }
            }
            else if (budget > 0)
            {
                // Distant cell: budgeted disable of its renderers, then its pure-ShadowsOnly LODGroups.
                int progress = _cellDisableProgress[c];
                if (progress == 0) _cellAllDisabled[c] = true;
                while (budget > 0 && progress < count)
                {
                    int i = start + progress++;
                    if (_rendState[i] == 2)
                    {
                        // Already disabled as a tiny prop: hand ownership to the distance cell for free.
                        _rendState[i] = 1;
                        _tinyDisabledCount--;
                    }
                    else if (_rendState[i] == 0)
                    {
                        MeshRenderer r = _renderers[i];
                        if (IsUnityAlive(r) && r.enabled)
                        {
                            if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                            {
                                r.enabled = false;
                                _rendState[i] = 1;
                                DisabledRenderers++;
                                ConsumeDisableBudget(ref budget, ref disabledCount, ref budgetStart, budgetLimit);
                            }
                            else
                            {
                                _cellAllDisabled[c] = false;
                            }
                        }
                    }
                }

                _cellDisableProgress[c] = progress;

                if (progress == count && _cellAllDisabled[c] && deadDone && _cellLodProgress[c] < lodCount)
                {
                    int lodProgress = _cellLodProgress[c];
                    while (budget > 0 && lodProgress < lodCount)
                    {
                        int k = lodStart + lodProgress++;
                        LODGroup g = _cellLodGroups[k];
                        if (!_cellLodDisabled[k] && IsUnityAlive(g) && g.enabled)
                        {
                            g.enabled = false;
                            _cellLodDisabled[k] = true;
                            DisabledLodGroups++;
                            ConsumeDisableBudget(ref budget, ref disabledCount, ref budgetStart, budgetLimit);
                        }
                    }

                    _cellLodProgress[c] = lodProgress;
                }

                if (progress < count || (_cellAllDisabled[c] && _deadAllDisabled && _cellLodProgress[c] < lodCount))
                    anyPending = true;
            }
            else if (_cellDisableProgress[c] < count || (_cellAllDisabled[c] && _deadAllDisabled && _cellLodProgress[c] < lodCount))
            {
                anyPending = true;
            }
        }

        _cellsNeedPass = anyPending;

        TinyPass:
        // 3. Optional tiny-prop cutoff for active cells (zero work when ShadowProxyMinSize == 0 and none disabled).
        if (!_tinyDirty && minSize <= 0f && _tinyDisabledCount > 0)
        {
            _tinyDirty = true;
            _tinyCursor = 0;
        }

        if (_tinyDirty)
        {
            while (_tinyCursor < _renderers.Length)
            {
                int i = _tinyCursor;
                byte state = _rendState[i];
                bool tiny = ShadowCullMath.IsTinyProp(_rendSize[i], minSize);
                if (state == 2 && !tiny)
                {
                    // Restores are unbudgeted so lowering the slider brings shadows back immediately.
                    MeshRenderer r = _renderers[i];
                    if (IsUnityAlive(r)) r.enabled = true;
                    _rendState[i] = 0;
                    _tinyDisabledCount--;
                    DisabledRenderers--;
                    _tinyCursor++;
                }
                else if (state == 0 && tiny && !_cellWantOff[_rendCell[i]])
                {
                    if (budget <= 0) break;
                    MeshRenderer r = _renderers[i];
                    if (IsUnityAlive(r) && r.enabled && r.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                    {
                        r.enabled = false;
                        _rendState[i] = 2;
                        _tinyDisabledCount++;
                        DisabledRenderers++;
                        ConsumeDisableBudget(ref budget, ref disabledCount, ref budgetStart, budgetLimit);
                    }

                    _tinyCursor++;
                }
                else
                {
                    _tinyCursor++;
                }
            }

            if (_tinyCursor >= _renderers.Length) _tinyDirty = false;
        }

        CheckInitialDrain:
        if (!_initialDrainDone)
        {
            bool allDeadDrained = _deadCursor >= _deadRenderers.Length
                && (!_deadAllDisabled || _deadLodCursor >= _deadLodGroups.Length);
            if (allDeadDrained && !_cellsNeedPass && !_tinyDirty)
            {
                _initialDrainDone = true;
                float settledSec = _raidStartUnscaled >= 0f ? Math.Max(0f, Time.unscaledTime - _raidStartUnscaled) : 0f;
                _log?.LogInfo($"[ShadowCasterCuller] Initial drain complete in {settledSec:F1}s (warmup={GetWarmupMode()}, disabled={DisabledRenderers} proxies, {DisabledLodGroups} LODGroups).");
            }
        }
    }

    /// <summary>
    /// Restores every renderer and LODGroup disabled by this feature (setting off, A/B pause,
    /// DistantShadow.InvalidateRenderers(), error, or raid exit). Keeps the built index so toggling
    /// back on mid-raid resumes cleanly without re-scanning the scene.
    /// </summary>
    public static void ShowAll()
    {
        for (int i = 0; i < _deadRenderers.Length; i++)
        {
            if (!_deadDisabled[i]) continue;
            MeshRenderer r = _deadRenderers[i];
            if (IsUnityAlive(r)) r.enabled = true;
            _deadDisabled[i] = false;
        }

        for (int i = 0; i < _renderers.Length; i++)
        {
            if (_rendState[i] == 0) continue;
            MeshRenderer r = _renderers[i];
            if (IsUnityAlive(r)) r.enabled = true;
            _rendState[i] = 0;
        }

        for (int i = 0; i < _deadLodGroups.Length; i++)
        {
            if (!_deadLodDisabled[i]) continue;
            LODGroup g = _deadLodGroups[i];
            if (IsUnityAlive(g)) g.enabled = true;
            _deadLodDisabled[i] = false;
        }

        for (int i = 0; i < _cellLodGroups.Length; i++)
        {
            if (!_cellLodDisabled[i]) continue;
            LODGroup g = _cellLodGroups[i];
            if (IsUnityAlive(g)) g.enabled = true;
            _cellLodDisabled[i] = false;
        }

        Array.Clear(_cellWantOff, 0, _cellWantOff.Length);
        Array.Clear(_cellDisableProgress, 0, _cellDisableProgress.Length);
        Array.Clear(_cellLodProgress, 0, _cellLodProgress.Length);
        for (int c = 0; c < _cellAllDisabled.Length; c++) _cellAllDisabled[c] = true;
        _deadCursor = 0;
        _deadAllDisabled = true;
        _deadLodCursor = 0;
        DisabledRenderers = 0;
        DisabledLodGroups = 0;
        _tinyDisabledCount = 0;
        _lastMinSize = Settings.ShadowProxyMinSize != null ? Math.Max(0f, Settings.ShadowProxyMinSize.Value) : 0f;
        _tinyDirty = _lastMinSize > 0f;
        _tinyCursor = 0;
        _cellsNeedPass = true;
        _hasLastStep = false;
        _camera = null;
        _lastKeepDist = -1f;
        _lastStepFrame = -1;
    }

    /// <summary>
    /// Drops all raid references when leaving a raid or shutting down.
    /// </summary>
    public static void Clear()
    {
        ShowAll();
        CullerBuildCache.Clear();
        DistantShadowIdleGate.Reset();
        _build?.Dispose();
        _build = null;
        _deadRenderers = Array.Empty<MeshRenderer>();
        _deadDisabled = Array.Empty<bool>();
        _deadLodGroups = Array.Empty<LODGroup>();
        _deadLodDisabled = Array.Empty<bool>();
        _renderers = Array.Empty<MeshRenderer>();
        _rendSize = Array.Empty<float>();
        _rendCell = Array.Empty<int>();
        _rendState = Array.Empty<byte>();
        _cellStart = Array.Empty<int>();
        _cellCenter = Array.Empty<Vector3>();
        _cellRadius = Array.Empty<float>();
        _cellLocalOnly = Array.Empty<bool>();
        _cellWantOff = Array.Empty<bool>();
        _cellDisableProgress = Array.Empty<int>();
        _cellAllDisabled = Array.Empty<bool>();
        _cellLodGroups = Array.Empty<LODGroup>();
        _cellLodDisabled = Array.Empty<bool>();
        _cellLodStart = Array.Empty<int>();
        _cellLodProgress = Array.Empty<int>();
        _built = false;
        _raidStartUnscaled = -1f;
        _buildScheduleAnchorUnscaled = -1f;
        _buildAt = -1f;
        _forceBuildAt = -1f;
        _initialDrainDone = false;
        _distantShadow = null;
        _distantShadowSearched = false;
        _camera = null;
        _updateShadowDistance = 0f;
        _managedLayerMask = 0;
        _lastStepFrame = -1;
        CameraTracker.Reset();
        ManagedRenderers = 0;
        DeadLayerRenderers = 0;
        LocalOnlyRenderers = 0;
        ManagedLodGroups = 0;
    }

    private static bool IsLevelObject(Component? c)
    {
        if (!IsUnityAlive(c))
            return false;
        var scene = c!.gameObject.scene;
        return scene.IsValid() && !string.Equals(scene.name, "DontDestroyOnLoad", StringComparison.Ordinal);
    }

    private static bool IsDynamicComponent(Component? c)
    {
        if (c == null)
            return false;

        return c is Rigidbody
            || c is Animator
            || c is Animation
            || c is InteractableObject
            || c is WorldInteractiveObject
            || c is Player
            || c is ObservedPlayerView
            || c is MovingPlatform
            || c is WindowBreaker
            || c is LampController
            || c is Turnable
            || c is PhysicsTriggerHandler
            || c is BTRView
            || c is VehicleBase
            || c is WheelDrive
            || c is SynchronizableObject
            || c is ExfiltrationSubscriber;
    }

    private static bool IsDynamicTransform(Transform? tr, Dictionary<Transform, bool> cache, List<Component> buffer)
    {
        if (tr == null)
            return false;

        if (cache.TryGetValue(tr, out bool cached))
            return cached;

        if (!IsLevelObject(tr) || (tr.gameObject.hideFlags & HideFlags.DontSave) != 0)
        {
            cache[tr] = true;
            return true;
        }

        bool dynamic = false;
        buffer.Clear();
        tr.gameObject.GetComponents(buffer);
        for (int i = 0; i < buffer.Count; i++)
        {
            if (IsDynamicComponent(buffer[i]))
            {
                dynamic = true;
                break;
            }
        }

        if (!dynamic && tr.parent != null)
            dynamic = IsDynamicTransform(tr.parent, cache, buffer);

        cache[tr] = dynamic;
        return dynamic;
    }

    private static IEnumerator<bool> Build()
    {
        CullerWarmupMode warmupMode = GetWarmupMode();
        long slice = (long)(CullerBuildPolicy.GetWarmupProfile(warmupMode).BuildSliceMs * Stopwatch.Frequency / 1000.0);
        long start = Stopwatch.GetTimestamp();

        // 1. Collect every Renderer and LODGroup whose .enabled or GameObject active state is
        //    controlled by EFT's own cullers so we never override them, plus inactive level light
        //    controllers needed for localShadowMask. Uses EFT's static registries for
        //    PerfectCullingCrossSceneGroup and ScreenDistanceSwitcher and a single time-sliced DFS
        //    walk over loaded level scenes (skipping all AssetBundle prefabs and DontDestroyOnLoad)
        //    instead of multiple un-yieldable FindObjectsByType(..., Include) global table scans.
        var gameSwitched = new HashSet<Renderer>();
        var gameSwitchedLods = new HashSet<LODGroup>();
        var rendererBuf = new List<Renderer>(32);
        var lodBuf = new List<LODGroup>(8);
        var contentBuf = new List<PerfectCullingCrossSceneContent>(4);

        List<PerfectCullingCrossSceneGroup>? allCrossGroups = PerfectCullingCrossSceneGroup.AllCrossGroups;
        if (allCrossGroups != null)
        {
            for (int i = 0; i < allCrossGroups.Count; i++)
            {
                if ((i & 3) == 0 && Stopwatch.GetTimestamp() - start > slice)
                {
                    yield return true;
                    start = Stopwatch.GetTimestamp();
                }

                PerfectCullingCrossSceneGroup crossScene = allCrossGroups[i];
                if (!IsUnityAlive(crossScene) || crossScene.bakeGroups == null) continue;
                Koenigz.PerfectCulling.PerfectCullingBakeGroup[] bakeGroups = crossScene.bakeGroups;
                for (int g = 0; g < bakeGroups.Length; g++)
                {
                    Koenigz.PerfectCulling.PerfectCullingBakeGroup group = bakeGroups[g];
                    if (group?.renderers != null) gameSwitched.UnionWith(group.renderers);
                }
            }
        }

        List<ScreenDistanceSwitcher>? allSwitchers = ScreenDistanceSwitcher.AllSwitchers;
        if (allSwitchers != null)
        {
            for (int i = 0; i < allSwitchers.Count; i++)
            {
                if ((i & 7) == 0 && Stopwatch.GetTimestamp() - start > slice)
                {
                    yield return true;
                    start = Stopwatch.GetTimestamp();
                }

                ScreenDistanceSwitcher switcher = allSwitchers[i];
                if (!IsUnityAlive(switcher)) continue;

                rendererBuf.Clear();
                switcher.GetComponentsInChildren(true, rendererBuf);
                for (int r = 0; r < rendererBuf.Count; r++) gameSwitched.Add(rendererBuf[r]);

                if (IsUnityAlive(switcher._controlLodGroup))
                {
                    gameSwitchedLods.Add(switcher._controlLodGroup);
                    rendererBuf.Clear();
                    switcher._controlLodGroup.GetComponentsInChildren(true, rendererBuf);
                    for (int r = 0; r < rendererBuf.Count; r++) gameSwitched.Add(rendererBuf[r]);
                }

                contentBuf.Clear();
                switcher.GetComponents(contentBuf);
                for (int c = 0; c < contentBuf.Count; c++)
                {
                    Koenigz.PerfectCulling.PerfectCullingBakeGroup[]? bakeGroups = contentBuf[c].BakeGroups;
                    if (bakeGroups == null) continue;
                    for (int g = 0; g < bakeGroups.Length; g++)
                    {
                        Koenigz.PerfectCulling.PerfectCullingBakeGroup group = bakeGroups[g];
                        if (group?.renderers != null) gameSwitched.UnionWith(group.renderers);
                    }
                }
            }
        }

        yield return true;
        start = Stopwatch.GetTimestamp();

        // Single time-sliced DFS walk over all loaded level scenes collecting active AND inactive
        // DisablerCullingObject, CullingObject (which includes subclass CullingLightObject),
        // LampController, ControlledLampGroup, and AreaLight components without touching loaded
        // AssetBundle prefabs.
        var disablers = new List<DisablerCullingObject>(64);
        var cullingObjects = new List<CullingObject>(256);
        var lampControllers = new List<LampController>(256);
        var controlledLampGroups = new List<ControlledLampGroup>(64);
        var cullingLights = new List<CullingLightObject>(256);
        var areaLights = new List<AreaLight>(64);

        var rootBuf = new List<GameObject>(128);
        var stackTr = new List<Transform>(256);
        var stackDepth = new List<byte>(256);
        List<MonoBehaviour>? monoBuf = new List<MonoBehaviour>(64);

        int sceneCount = SceneManager.sceneCount;
        for (int s = 0; s < sceneCount; s++)
        {
            Scene scene = SceneManager.GetSceneAt(s);
            if (!scene.isLoaded || string.Equals(scene.name, "DontDestroyOnLoad", StringComparison.Ordinal))
                continue;

            rootBuf.Clear();
            scene.GetRootGameObjects(rootBuf);
            for (int r = rootBuf.Count - 1; r >= 0; r--)
            {
                GameObject root = rootBuf[r];
                if (!IsUnityAlive(root)) continue;
                stackTr.Add(root.transform);
                stackDepth.Add(0);
            }
        }

        int visitedNodes = 0;
        while (stackTr.Count > 0)
        {
            int last = stackTr.Count - 1;
            Transform tr = stackTr[last];
            byte depth = stackDepth[last];
            stackTr.RemoveAt(last);
            stackDepth.RemoveAt(last);

            if (!IsUnityAlive(tr)) continue;

            int childCount = tr.childCount;
            if (childCount == 0)
            {
                ClassifyMonoBehaviours(tr, includeChildren: false, monoBuf, disablers, cullingObjects, lampControllers, controlledLampGroups, cullingLights, areaLights);
                visitedNodes++;
                if ((visitedNodes & 31) == 0 && Stopwatch.GetTimestamp() - start > slice)
                {
                    yield return true;
                    start = Stopwatch.GetTimestamp();
                }
            }
            else if (CullerBuildPolicy.ShouldExpandSceneNode(depth, childCount))
            {
                ClassifyMonoBehaviours(tr, includeChildren: false, monoBuf, disablers, cullingObjects, lampControllers, controlledLampGroups, cullingLights, areaLights);
                byte nextDepth = (byte)(depth + 1);
                for (int c = childCount - 1; c >= 0; c--)
                {
                    Transform child = tr.GetChild(c);
                    if (IsUnityAlive(child))
                    {
                        stackTr.Add(child);
                        stackDepth.Add(nextDepth);
                    }
                }

                visitedNodes++;
                if ((visitedNodes & 15) == 0 && Stopwatch.GetTimestamp() - start > slice)
                {
                    yield return true;
                    start = Stopwatch.GetTimestamp();
                }
            }
            else
            {
                ClassifyMonoBehaviours(tr, includeChildren: true, monoBuf, disablers, cullingObjects, lampControllers, controlledLampGroups, cullingLights, areaLights);

                if (Stopwatch.GetTimestamp() - start > slice)
                {
                    yield return true;
                    start = Stopwatch.GetTimestamp();
                }
            }
        }

        rootBuf.Clear();
        monoBuf.Clear();
        monoBuf = null;

        for (int i = 0; i < disablers.Count; i++)
        {
            if (Stopwatch.GetTimestamp() - start > slice)
            {
                yield return true;
                start = Stopwatch.GetTimestamp();
            }

            DisablerCullingObject disabler = disablers[i];
            if (!IsUnityAlive(disabler)) continue;
            AddDisablerComponents(disabler._componentsToTurnOff, gameSwitched, gameSwitchedLods);
            AddDisablerComponents(disabler._compsToTurnOffWhoIgnoreInversedColliders, gameSwitched, gameSwitchedLods);
            AddDisablerGameObjects(disabler._gameObjectsToTurnOff, gameSwitched, gameSwitchedLods, rendererBuf, lodBuf);
        }
        disablers.Clear();

        for (int i = 0; i < cullingObjects.Count; i++)
        {
            if ((i & 15) == 0 && Stopwatch.GetTimestamp() - start > slice)
            {
                yield return true;
                start = Stopwatch.GetTimestamp();
            }

            CullingObject cullingObj = cullingObjects[i];
            if (!IsUnityAlive(cullingObj)) continue;
            AddDisablerComponents(cullingObj._componentsToTurnOff, gameSwitched, gameSwitchedLods);
            AddDisablerGameObjects(cullingObj._gameObjectsToTurnOff, gameSwitched, gameSwitchedLods, rendererBuf, lodBuf);
        }
        cullingObjects.Clear();
        rendererBuf.Clear();
        lodBuf.Clear();
        contentBuf.Clear();

        yield return true;
        start = Stopwatch.GetTimestamp();

        // 2. Separate directional vs local shadow light masks so inactive pooled weapon lights and
        //    short-range local spotlights (often cullingMask == -1) never pollute directionalShadowMask.
        //    Layers excluded from directional lights but cast by local Point/Spot/Area shadow lights
        //    (e.g. Layer 21 CullingMask on Streets) get local-only spatial cells capped at 40 m / 50 m;
        //    layers excluded from both are permanently dead.
        int directionalShadowMask = 0;
        int localShadowMask = 0;
        if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance?.LightObject is { } skyLightObj && IsUnityAlive(skyLightObj))
        {
            Light? skyLight = skyLightObj.GetComponent<Light>();
            if (IsUnityAlive(skyLight)) directionalShadowMask |= skyLight!.cullingMask;
        }

        foreach (Light light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
        {
            if (!IsUnityAlive(light) || !light.enabled || !light.gameObject.activeInHierarchy || !IsLevelObject(light))
                continue;
            if (light.shadows == LightShadows.None)
                continue;
            if (light.type == LightType.Directional)
                directionalShadowMask |= light.cullingMask;
            else
                localShadowMask |= light.cullingMask;
        }

        for (int i = 0; i < lampControllers.Count; i++)
        {
            LampController lamp = lampControllers[i];
            if (!IsUnityAlive(lamp) || lamp.Lights == null) continue;
            Light[] lights = lamp.Lights;
            for (int l = 0; l < lights.Length; l++)
            {
                Light light = lights[l];
                if (IsUnityAlive(light) && light.shadows != LightShadows.None
                    && light.type != LightType.Directional && IsLevelObject(light))
                    localShadowMask |= light.cullingMask;
            }
        }
        lampControllers.Clear();

        for (int i = 0; i < controlledLampGroups.Count; i++)
        {
            ControlledLampGroup lampGroup = controlledLampGroups[i];
            if (!IsUnityAlive(lampGroup) || lampGroup._lights == null) continue;
            Light[] lights = lampGroup._lights;
            for (int l = 0; l < lights.Length; l++)
            {
                Light light = lights[l];
                if (IsUnityAlive(light) && light.shadows != LightShadows.None
                    && light.type != LightType.Directional && IsLevelObject(light))
                    localShadowMask |= light.cullingMask;
            }
        }
        controlledLampGroups.Clear();

        for (int i = 0; i < cullingLights.Count; i++)
        {
            CullingLightObject clo = cullingLights[i];
            if (IsUnityAlive(clo) && IsUnityAlive(clo._light) && clo._initialShadowsMode != LightShadows.None
                && clo._light.type != LightType.Directional && IsLevelObject(clo._light))
                localShadowMask |= clo._light.cullingMask;
        }
        cullingLights.Clear();

        for (int i = 0; i < areaLights.Count; i++)
        {
            AreaLight area = areaLights[i];
            if (IsUnityAlive(area) && area.m_Shadows && IsLevelObject(area))
                localShadowMask |= area.m_ShadowCullingMask.value;
        }
        areaLights.Clear();

        int skipLayers = 0;
        foreach (string layer in new[] { "Loot", "Interactive", "PlayerRenderers", "Player", "Deadbody", "Shells", "Weapon Preview", "UI", "Sky", "LevelBorder" })
        {
            int index = LayerMask.NameToLayer(layer);
            if (index >= 0) skipLayers |= 1 << index;
        }

        yield return true;

        // 3. Scan static ShadowsOnly MeshRenderers into dead-layer vs 16 m directional/local-only cells.
        //    Give FindObjectsByType<MeshRenderer> its own frame before starting the time-sliced loop.
        var moving = new Dictionary<Transform, bool>(1024);
        var tempComponents = new List<Component>(16);
        var deadList = new List<MeshRenderer>();
        var spatialList = new List<(bool LocalOnly, long Key, MeshRenderer Renderer, Vector3 Center, float Radius, float MaxAxis)>();
        int localOnlyCount = 0;
        int managedLayerMask = 0;
        MeshRenderer[] allRenderers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None);

        yield return true;
        start = Stopwatch.GetTimestamp();

        for (int n = 0; n < allRenderers.Length; n++)
        {
            if ((n & 63) == 0 && Stopwatch.GetTimestamp() - start > slice)
            {
                yield return true;
                start = Stopwatch.GetTimestamp();
            }

            MeshRenderer r = allRenderers[n];
            if (!IsUnityAlive(r) || r.shadowCastingMode != ShadowCastingMode.ShadowsOnly || !r.enabled) continue;
            if (gameSwitched.Contains(r)) continue;
            GameObject go = r.gameObject;
            if (!go.activeInHierarchy) continue;
            if ((go.hideFlags & HideFlags.DontSave) != 0 || (r.hideFlags & HideFlags.DontSave) != 0) continue;
            int layer = go.layer;
            if ((skipLayers & (1 << layer)) != 0) continue;
            if (IsDynamicTransform(r.transform, moving, tempComponents)) continue;

            Bounds bounds = r.bounds;
            float radius = bounds.extents.magnitude;
            if (!(radius > 0f && radius < 5000f)) continue;
            if ((uint)layer < 32u) managedLayerMask |= 1 << layer;

            ShadowCullMath.ShadowLayerKind layerKind = ShadowCullMath.ClassifyShadowLayer(directionalShadowMask, localShadowMask, layer);
            if (layerKind == ShadowCullMath.ShadowLayerKind.Dead)
            {
                deadList.Add(r);
                continue;
            }

            bool localOnly = layerKind == ShadowCullMath.ShadowLayerKind.LocalOnly;
            if (localOnly) localOnlyCount++;

            Vector3 size = bounds.size;
            float maxAxis = Math.Max(size.x, Math.Max(size.y, size.z));
            Vector3 center = bounds.center;
            bool big = radius > CellSize;
            long key = big
                ? long.MinValue + n
                : ((long)Mathf.FloorToInt(center.x / CellSize) & 0x1FFFFF) << 42
                  | ((long)Mathf.FloorToInt(center.y / CellSize) & 0x1FFFFF) << 21
                  | ((long)Mathf.FloorToInt(center.z / CellSize) & 0x1FFFFF);
            spatialList.Add((localOnly, key, r, center, radius, maxAxis));
        }

        yield return true;
        start = Stopwatch.GetTimestamp();

        // 4. Sort spatial renderers by (LocalOnly, cell key) and pack flat cell arrays.
        spatialList.Sort((a, b) =>
        {
            int cmp = a.LocalOnly.CompareTo(b.LocalOnly);
            return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
        });

        yield return true;

        int count = spatialList.Count;
        _renderers = new MeshRenderer[count];
        _rendSize = new float[count];
        _rendCell = new int[count];
        _rendState = new byte[count];

        var starts = new List<int>();
        var mins = new List<Vector3>();
        var maxs = new List<Vector3>();
        var cellLocalFlags = new List<bool>();
        int localCells = 0;
        var rendererOwner = new Dictionary<Renderer, int>(deadList.Count + count);
        for (int i = 0; i < deadList.Count; i++) rendererOwner[deadList[i]] = -1;

        int cellIdx = -1;
        for (int i = 0; i < count; i++)
        {
            (bool localOnly, long key, MeshRenderer r, Vector3 center, float radius, float maxAxis) = spatialList[i];
            if (i == 0 || localOnly != spatialList[i - 1].LocalOnly || key != spatialList[i - 1].Key)
            {
                cellIdx++;
                starts.Add(i);
                mins.Add(center - Vector3.one * radius);
                maxs.Add(center + Vector3.one * radius);
                cellLocalFlags.Add(localOnly);
                if (localOnly) localCells++;
            }
            else
            {
                mins[cellIdx] = Vector3.Min(mins[cellIdx], center - Vector3.one * radius);
                maxs[cellIdx] = Vector3.Max(maxs[cellIdx], center + Vector3.one * radius);
            }

            _renderers[i] = r;
            _rendSize[i] = maxAxis;
            _rendCell[i] = cellIdx;
            rendererOwner[r] = cellIdx;
        }

        starts.Add(count);
        int cells = mins.Count;
        _cellStart = starts.ToArray();
        _cellCenter = new Vector3[cells];
        _cellRadius = new float[cells];
        _cellLocalOnly = cellLocalFlags.ToArray();
        _cellWantOff = new bool[cells];
        _cellDisableProgress = new int[cells];
        _cellAllDisabled = new bool[cells];
        for (int c = 0; c < cells; c++)
        {
            _cellCenter[c] = (mins[c] + maxs[c]) * 0.5f;
            _cellRadius[c] = (maxs[c] - mins[c]).magnitude * 0.5f;
            _cellAllDisabled[c] = true;
        }

        _deadRenderers = deadList.ToArray();
        _deadDisabled = new bool[_deadRenderers.Length];
        _deadCursor = 0;
        _deadAllDisabled = true;

        yield return true;
        start = Stopwatch.GetTimestamp();

        // 5. Find pure-ShadowsOnly LODGroups (every renderer in every LOD is managed by us).
        //    Reuse StaticLodCuller's active LODGroup[] handoff when available to avoid a second scan.
        var deadLods = new List<LODGroup>();
        var cellLods = new List<(int Cell, LODGroup Group)>();
        if (!CullerBuildCache.TryTakeLodGroups(Time.unscaledTime, out LODGroup[]? allLods) || allLods == null)
        {
            allLods = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsSortMode.None);
            yield return true;
            start = Stopwatch.GetTimestamp();
        }

        for (int n = 0; n < allLods.Length; n++)
        {
            if ((n & 63) == 0 && Stopwatch.GetTimestamp() - start > slice)
            {
                yield return true;
                start = Stopwatch.GetTimestamp();
            }

            LODGroup group = allLods[n];
            if (!IsUnityAlive(group) || !group.enabled || !group.gameObject.activeInHierarchy || gameSwitchedLods.Contains(group)) continue;
            if ((skipLayers & (1 << group.gameObject.layer)) != 0) continue;
            if (IsDynamicTransform(group.transform, moving, tempComponents)) continue;

            LOD[] lods = group.GetLODs();
            bool anyRenderer = false;
            bool allManaged = true;
            int singleCell = -2; // -2: none yet, -1: dead-only so far, >= 0: spatial cell index

            for (int l = 0; l < lods.Length && allManaged; l++)
            {
                Renderer[]? rends = lods[l].renderers;
                if (rends == null) continue;
                for (int rIdx = 0; rIdx < rends.Length; rIdx++)
                {
                    Renderer member = rends[rIdx];
                    if (!IsUnityAlive(member)) continue;
                    anyRenderer = true;
                    if (!rendererOwner.TryGetValue(member, out int owner))
                    {
                        allManaged = false;
                        break;
                    }

                    if (owner == -1)
                    {
                        if (singleCell == -2) singleCell = -1;
                    }
                    else if (singleCell < 0)
                    {
                        singleCell = owner;
                    }
                    else if (singleCell != owner)
                    {
                        // Spans multiple spatial cells: leave LODGroup enabled; renderers still cull per cell.
                        allManaged = false;
                        break;
                    }
                }
            }

            if (!anyRenderer || !allManaged) continue;
            if (singleCell == -1) deadLods.Add(group);
            else if (singleCell >= 0) cellLods.Add((singleCell, group));
        }

        _deadLodGroups = deadLods.ToArray();
        _deadLodDisabled = new bool[_deadLodGroups.Length];
        _deadLodCursor = 0;

        cellLods.Sort((a, b) => a.Cell.CompareTo(b.Cell));
        _cellLodGroups = new LODGroup[cellLods.Count];
        _cellLodDisabled = new bool[cellLods.Count];
        _cellLodStart = new int[cells + 1];
        _cellLodProgress = new int[cells];
        int cursor = 0;
        for (int c = 0; c < cells; c++)
        {
            _cellLodStart[c] = cursor;
            while (cursor < cellLods.Count && cellLods[cursor].Cell == c)
            {
                _cellLodGroups[cursor] = cellLods[cursor].Group;
                cursor++;
            }
        }

        _cellLodStart[cells] = cursor;

        DeadLayerRenderers = _deadRenderers.Length;
        LocalOnlyRenderers = localOnlyCount;
        ManagedRenderers = _deadRenderers.Length + _renderers.Length;
        ManagedLodGroups = _deadLodGroups.Length + _cellLodGroups.Length;

        int receivingMask = 0;
        if (ManagedRenderers > 0)
        {
            for (int i = 0; i < ShadowReceivingWorldLayers.Length; i++)
            {
                int l = LayerMask.NameToLayer(ShadowReceivingWorldLayers[i]);
                if (l >= 0) receivingMask |= 1 << l;
            }
        }
        _managedLayerMask = (managedLayerMask | receivingMask) & ~skipLayers;
        float builtSec = _raidStartUnscaled >= 0f ? Math.Max(0f, Time.unscaledTime - _raidStartUnscaled) : 0f;
        _log?.LogInfo($"[ShadowCasterCuller] {ManagedRenderers} static ShadowsOnly proxies ({DeadLayerRenderers} dead-layer, {LocalOnlyRenderers} local-only in {localCells} cells, {_renderers.Length - LocalOnlyRenderers} directional in {cells - localCells} cells), {ManagedLodGroups} pure-ShadowsOnly LODGroups ({_deadLodGroups.Length} dead-layer, {_cellLodGroups.Length} spatial), dir mask 0x{directionalShadowMask:X8}, local mask 0x{localShadowMask:X8} (warmup={warmupMode}, +{builtSec:F1}s)");
    }

    private static void ClassifyMonoBehaviours(
        Transform tr,
        bool includeChildren,
        List<MonoBehaviour> buffer,
        List<DisablerCullingObject> disablers,
        List<CullingObject> cullingObjects,
        List<LampController> lampControllers,
        List<ControlledLampGroup> controlledLampGroups,
        List<CullingLightObject> cullingLights,
        List<AreaLight> areaLights)
    {
        buffer.Clear();
        if (includeChildren)
            tr.GetComponentsInChildren(true, buffer);
        else
            tr.GetComponents(buffer);

        for (int i = 0; i < buffer.Count; i++)
        {
            MonoBehaviour c = buffer[i];
            if (c is DisablerCullingObject d)
            {
                disablers.Add(d);
            }
            else if (c is CullingObject co)
            {
                cullingObjects.Add(co);
                if (co is CullingLightObject clo) cullingLights.Add(clo);
            }
            else if (c is LampController lc)
            {
                lampControllers.Add(lc);
            }
            else if (c is ControlledLampGroup clg)
            {
                controlledLampGroups.Add(clg);
            }
            else if (c is AreaLight al)
            {
                areaLights.Add(al);
            }
        }

        // Clear immediately so no MonoBehaviour references are held across yield return boundaries.
        buffer.Clear();
    }

    private static void AddDisablerComponents(List<Component>? components, HashSet<Renderer> renderers, HashSet<LODGroup> lods)
    {
        if (components == null) return;
        for (int i = 0; i < components.Count; i++)
        {
            Component c = components[i];
            if (c is Renderer r) renderers.Add(r);
            else if (c is LODGroup g) lods.Add(g);
        }
    }

    private static void AddDisablerGameObjects(
        List<GameObject>? objects,
        HashSet<Renderer> renderers,
        HashSet<LODGroup> lods,
        List<Renderer> rendererBuf,
        List<LODGroup> lodBuf)
    {
        if (objects == null) return;
        for (int i = 0; i < objects.Count; i++)
        {
            GameObject go = objects[i];
            if (!IsUnityAlive(go)) continue;

            rendererBuf.Clear();
            go.GetComponentsInChildren(true, rendererBuf);
            for (int r = 0; r < rendererBuf.Count; r++) renderers.Add(rendererBuf[r]);

            lodBuf.Clear();
            go.GetComponentsInChildren(true, lodBuf);
            for (int l = 0; l < lodBuf.Count; l++) lods.Add(lodBuf[l]);
        }
    }

    // If EFT ever triggers DistantShadow.InvalidateRenderers() mid-raid (for example on a graphics
    // quality change), restore disabled proxies first so DistantShadow reads true non-zero bounds.
    private static void InvalidateRenderersPrefix(DistantShadow __instance)
    {
        if (!_built && RuntimeGate.InRaid && IsUnityAlive(__instance))
            _distantShadow = __instance;

        if (DisabledRenderers > 0 || DisabledLodGroups > 0)
            ShowAll();
    }

    /// <summary>
    /// Pauses restarting DistantShadow's 68k-object depth render pass after warmup until the sun
    /// direction shifts &gt;= DistantShadowSunDeg (default 2.0 deg) or the player camera moves
    /// &gt;= DistantShadowMoveMeters (default 120 m) from where the active shadowmap was centered,
    /// while keeping the shadow-mask compute buffer and blend timer running to completion.
    /// </summary>
    private static class DistantShadowIdleGate
    {
        private static class GateFields
        {
            internal static readonly AccessTools.FieldRef<DistantShadow, int> ObjectsToRender =
                AccessTools.FieldRefAccess<DistantShadow, int>("_objectsToRenderCount");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> ImpostorsToRender =
                AccessTools.FieldRefAccess<DistantShadow, int>("_impostorsToRenderCount");
            internal static readonly AccessTools.FieldRef<DistantShadow, CommandBuffer?> RenderObjectsCmdBuf =
                AccessTools.FieldRefAccess<DistantShadow, CommandBuffer?>("_renderObjectsCmdBuf");
            internal static readonly AccessTools.FieldRef<DistantShadow, List<DistantShadow.DrawRecord>?> RenderList =
                AccessTools.FieldRefAccess<DistantShadow, List<DistantShadow.DrawRecord>?>("_renderList");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> WarmupFrames =
                AccessTools.FieldRefAccess<DistantShadow, int>("WarmupFramesCount");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> PostWarmupFrames =
                AccessTools.FieldRefAccess<DistantShadow, int>("PostWarmupFramesCount");
            internal static readonly AccessTools.FieldRef<DistantShadow, float> CurrentBlendTime =
                AccessTools.FieldRefAccess<DistantShadow, float>("_currentBlendTime");
            internal static readonly AccessTools.FieldRef<DistantShadow, float> StartRenderTime =
                AccessTools.FieldRefAccess<DistantShadow, float>("_startShadowmapRenderTime");
            internal static readonly AccessTools.FieldRef<DistantShadow, float> FullRenderTime =
                AccessTools.FieldRefAccess<DistantShadow, float>("_fullShadowmapRenderTime");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> ActiveShadowOld =
                AccessTools.FieldRefAccess<DistantShadow, int>("_activeShadowDepthTextureOld");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> ActiveShadow =
                AccessTools.FieldRefAccess<DistantShadow, int>("_activeShadowDepthTexture");
            internal static readonly AccessTools.FieldRef<DistantShadow, int> ActiveRender =
                AccessTools.FieldRefAccess<DistantShadow, int>("_activeRenderDepthTexture");
            internal static readonly AccessTools.FieldRef<DistantShadow, RenderTexture[]?> DepthRts =
                AccessTools.FieldRefAccess<DistantShadow, RenderTexture[]?>("_depthRTs");
            internal static readonly AccessTools.FieldRef<DistantShadow, RenderTexture?> CurrentTarget =
                AccessTools.FieldRefAccess<DistantShadow, RenderTexture?>("_currentTargetTexture");
            internal static readonly AccessTools.FieldRef<DistantShadow, List<DistantShadow.CachedParameters>?> ParamsCache =
                AccessTools.FieldRefAccess<DistantShadow, List<DistantShadow.CachedParameters>?>("CameraParametersCache");
            internal static readonly AccessTools.FieldRef<DistantShadow, Vector3> LightDirection =
                AccessTools.FieldRefAccess<DistantShadow, Vector3>("_lightDirection");

            internal static void EnsureBound()
            {
                _ = ObjectsToRender;
                _ = ImpostorsToRender;
                _ = RenderObjectsCmdBuf;
                _ = RenderList;
                _ = WarmupFrames;
                _ = PostWarmupFrames;
                _ = CurrentBlendTime;
                _ = StartRenderTime;
                _ = FullRenderTime;
                _ = ActiveShadowOld;
                _ = ActiveShadow;
                _ = ActiveRender;
                _ = DepthRts;
                _ = CurrentTarget;
                _ = ParamsCache;
                _ = LightDirection;
            }
        }

        private static bool _gateInitialized;
        private static DistantShadow? _observed;
        private static DistantShadow? _tracked;
        private static Camera? _clearCam;
        private static int _instanceId;
        private static bool _passWasRunning;
        private static bool _sawPassRender;
        private static bool _idlePaused;
        private static bool _clearPending;
        private static bool _startNextFrame;
        private static bool _hasPassStartCamPos;
        private static Vector3 _passStartCamPos;
        private static Vector3 _idleSunDir;
        private static Vector3 _idleCamPos;

        internal static bool IsPaused => _idlePaused;
        internal static bool IsHookInstalled => _gateInitialized;
        internal static DistantShadow? ObservedInstance => _observed;

        internal static void Init(Harmony harmony, ManualLogSource log)
        {
            if (_gateInitialized)
                return;

            try
            {
                GateFields.EnsureBound();

                MethodInfo? mUpdate = AccessTools.Method(typeof(DistantShadow), nameof(DistantShadow.Update), Type.EmptyTypes);
                if (mUpdate == null)
                {
                    RuntimeGate.MarkUnavailable(Settings.PauseIdleDistantShadows, "DistantShadow.Update not found");
                    return;
                }

                harmony.Patch(
                    mUpdate,
                    prefix: new HarmonyMethod(typeof(DistantShadowIdleGate), nameof(UpdatePrefix)),
                    postfix: new HarmonyMethod(typeof(DistantShadowIdleGate), nameof(UpdatePostfix)));

                MethodInfo? mOnDestroy = AccessTools.Method(typeof(DistantShadow), nameof(DistantShadow.OnDestroy), Type.EmptyTypes);
                if (mOnDestroy != null)
                {
                    harmony.Patch(
                        mOnDestroy,
                        postfix: new HarmonyMethod(typeof(DistantShadowIdleGate), nameof(OnDestroyPostfix)));
                }

                Camera.onPostRender += OnPostRender;
                _gateInitialized = true;
            }
            catch (Exception ex)
            {
                RuntimeGate.MarkUnavailable(Settings.PauseIdleDistantShadows, ex.Message);
            }
        }

        internal static void Shutdown()
        {
            if (_gateInitialized)
            {
                Camera.onPostRender -= OnPostRender;
            }

            Reset();
            _gateInitialized = false;
        }

        internal static void Reset()
        {
            // Respect Unity fake-null rule during scene teardown / OnDestroy.
            if (IsUnityAlive(_tracked))
            {
                try
                {
                    RecoverToVanilla(_tracked!);
                }
                catch
                {
                    // Ignore teardown errors on a dying scene component.
                }
            }

            _observed = null;
            _tracked = null;
            _clearCam = null;
            _instanceId = 0;
            _passWasRunning = false;
            _sawPassRender = false;
            _idlePaused = false;
            _clearPending = false;
            _startNextFrame = false;
            _hasPassStartCamPos = false;
            _passStartCamPos = Vector3.zero;
            _idleSunDir = Vector3.zero;
            _idleCamPos = Vector3.zero;
        }

        private static void OnDestroyPostfix(DistantShadow __instance)
        {
            if (ReferenceEquals(__instance, _distantShadow))
                _distantShadow = null;
            if (ReferenceEquals(__instance, _tracked) || ReferenceEquals(__instance, _observed))
                Reset();
        }

        // Confirms MasterCamera actually rendered Frame W with a non-empty clear CommandBuffer so
        // Frame W+1 never draws onto an uncleared depth RT if MasterCamera skipped rendering or
        // DisableFeature() cleared _renderObjectsCmdBuf mid-frame.
        private static void OnPostRender(Camera cam)
        {
            if (_passWasRunning && IsUnityAlive(_tracked) && ReferenceEquals(cam, _tracked!.MasterCamera))
                _sawPassRender = true;

            if (!_clearPending || !ReferenceEquals(cam, _clearCam)) return;
            if (IsUnityAlive(_tracked) && _tracked!.isActiveAndEnabled
                && GateFields.RenderObjectsCmdBuf(_tracked) is { sizeInBytes: > 0 })
            {
                _clearPending = false;
                _clearCam = null;
                _startNextFrame = true;
            }
        }

        private static bool TryGetSunDirection(DistantShadow ds, out Vector3 dir)
        {
            if (TODSkyProvider.IsAvailable)
            {
                Light? lightObj = TODSkyProvider.Instance?.LightObject;
                if (IsUnityAlive(lightObj))
                {
                    Vector3 v = -lightObj!.transform.forward;
                    if (v.sqrMagnitude > 1e-6f)
                    {
                        dir = v.normalized;
                        return true;
                    }
                }
            }

            Vector3 fallback = GateFields.LightDirection(ds);
            if (fallback.sqrMagnitude > 1e-6f)
            {
                dir = fallback.normalized;
                return true;
            }

            dir = Vector3.zero;
            return false;
        }

        // Restores vanilla state without double-swapping an unrendered RT into _activeShadowDepthTexture:
        // when we already swapped on pause entry, pointing ActiveRender back at ActiveShadow makes
        // vanilla keep ActiveShadow valid and advance ActiveRender to the next free RT with clear enabled.
        private static void RecoverToVanilla(DistantShadow ds)
        {
            if ((_idlePaused || _clearPending || _startNextFrame) && GateFields.DepthRts(ds) is { Length: >= 2 } rts)
            {
                int active = GateFields.ActiveShadow(ds);
                if ((uint)active < (uint)rts.Length) GateFields.ActiveRender(ds) = active;
            }

            if (GateFields.ObjectsToRender(ds) < 0) GateFields.ObjectsToRender(ds) = 0;
            _idlePaused = false;
            _clearPending = false;
            _clearCam = null;
            _startNextFrame = false;
            _passWasRunning = false;
            _sawPassRender = false;
            _hasPassStartCamPos = false;
        }

        // __state: 0 = pass through, 1 = idle paused (clear cmdBuf), 2 = wakeup clear frame.
        private static void UpdatePrefix(DistantShadow __instance, out byte __state)
        {
            __state = 0;
            if (!RuntimeGate.InRaid)
            {
                if (_tracked is not null || _observed is not null || _clearCam is not null || _idlePaused || _clearPending || _startNextFrame || _instanceId != 0)
                    Reset();
                return;
            }

            bool cullNeedsWarmup = !_built && IsCullEnabled();
            if (cullNeedsWarmup && IsUnityAlive(__instance))
                _observed = __instance;
            else if (!cullNeedsWarmup && _observed is not null)
                _observed = null;

            bool gateOn = IsIdleGateEnabled();
            if (!gateOn && !_idlePaused && !_clearPending && !_startNextFrame)
            {
                if (_tracked is not null || _clearCam is not null || _passWasRunning || _instanceId != 0)
                {
                    DistantShadow? savedObserved = _observed;
                    Reset();
                    _observed = savedObserved;
                }
                return;
            }

            if (!TODSkyProvider.IsAvailable || !IsUnityAlive(__instance.MasterCamera) || !__instance.MasterCamera.isActiveAndEnabled)
            {
                if (IsUnityAlive(__instance.MasterCamera) && __instance.MasterCamera.enabled
                    && (_idlePaused || _clearPending || _startNextFrame || GateFields.ObjectsToRender(__instance) < 0))
                {
                    RecoverToVanilla(__instance);
                }
                else if (_passWasRunning)
                {
                    _passWasRunning = false;
                    _sawPassRender = false;
                    _hasPassStartCamPos = false;
                }
                return;
            }

            try
            {
                int id = __instance.GetInstanceID();
                if (id != _instanceId)
                {
                    DistantShadow? savedObserved = _observed;
                    Reset();
                    _observed = savedObserved;
                    _instanceId = id;
                    _tracked = __instance;
                }

                ref int objCount = ref GateFields.ObjectsToRender(__instance);
                int impCount = GateFields.ImpostorsToRender(__instance);
                List<DistantShadow.DrawRecord>? renderList = GateFields.RenderList(__instance);
                bool warmupActive = GateFields.WarmupFrames(__instance) > 0 || GateFields.PostWarmupFrames(__instance) > 0
                    || __instance.InvalidateRenderersOnNextUpdate || renderList == null || renderList.Count == 0;

                if (warmupActive)
                {
                    if (_idlePaused || _clearPending || _startNextFrame || objCount < 0)
                    {
                        RecoverToVanilla(__instance);
                    }
                    else
                    {
                        _passWasRunning = objCount > 0 || impCount > 0;
                        _hasPassStartCamPos = false;
                    }

                    return;
                }

                // If Frame W's clear was queued but MasterCamera never rendered that frame
                // (or DisableFeature cleared the CommandBuffer), fall back cleanly to vanilla
                // so vanilla clears and starts the next pass without a double-swap.
                if (_clearPending)
                {
                    RecoverToVanilla(__instance);
                    return;
                }

                // Frame W+1 after OnPostRender confirmed Frame W cleared _currentTargetTexture:
                // start the new pass directly without swapping _activeShadowDepthTexture again.
                if (_startNextFrame)
                {
                    RenderTexture[]? prevRts = GateFields.DepthRts(__instance);
                    int prevIdx = GateFields.ActiveRender(__instance);
                    if (prevRts == null || prevRts.Length < 2 || (uint)prevIdx >= (uint)prevRts.Length
                        || !IsUnityAlive(prevRts[prevIdx])
                        || prevRts[prevIdx].width != __instance.ShadowPixelsSize
                        || prevRts[prevIdx].height != __instance.ShadowPixelsSize)
                    {
                        // Resolution changed between Frame W and W+1: restore ActiveRender = ActiveShadow
                        // so vanilla recreates and clears RTs without sampling a blank texture.
                        RecoverToVanilla(__instance);
                        return;
                    }

                    List<DistantShadow.CachedParameters>? cache = GateFields.ParamsCache(__instance);
                    if (cache == null)
                    {
                        RecoverToVanilla(__instance);
                        return;
                    }

                    while (prevRts.Length > cache.Count) cache.Add(new DistantShadow.CachedParameters());
                    GateFields.CurrentTarget(__instance) = prevRts[prevIdx];
                    __instance.method_13();
                    __instance.CacheParameters(prevIdx);
                    GateFields.StartRenderTime(__instance) = Time.time;
                    objCount = renderList!.Count;
                    GateFields.ImpostorsToRender(__instance) = MonoBehaviourSingleton<ImpostorsRenderer>.Instance?.ImpostorsToRenderCount ?? 0;
                    _startNextFrame = false;
                    _idlePaused = false;
                    _passWasRunning = objCount > 0 || GateFields.ImpostorsToRender(__instance) > 0;
                    _passStartCamPos = __instance.MasterCamera.transform.position;
                    _hasPassStartCamPos = true;
                    return;
                }

                if (_idlePaused)
                {
                    Vector3 camPos = __instance.MasterCamera.transform.position;
                    float sunDeltaDeg = ShadowCullMath.ClampDistantSunDeltaDeg(Settings.DistantShadowSunDeg.Value);
                    float camMoveMeters = ShadowCullMath.ClampDistantCamMoveMeters(Settings.DistantShadowMoveMeters.Value);
                    bool resume = !gateOn || !TryGetSunDirection(__instance, out Vector3 curSun)
                        || ShadowCullMath.ShouldResumeDistantShadow(
                            _idleSunDir.x, _idleSunDir.y, _idleSunDir.z,
                            curSun.x, curSun.y, curSun.z,
                            _idleCamPos.x, _idleCamPos.y, _idleCamPos.z,
                            camPos.x, camPos.y, camPos.z,
                            sunDeltaDeg,
                            camMoveMeters);

                    // Keep sentinel -1 during Update() so vanilla does not double-swap into an
                    // unrendered RT; Postfix clears either the whole cmdBuf (1) or the next RT (2).
                    objCount = -1;
                    __state = resume ? (byte)2 : (byte)1;
                    return;
                }

                if (objCount > 0 || impCount > 0)
                {
                    if (!_passWasRunning)
                    {
                        _passStartCamPos = __instance.MasterCamera.transform.position;
                        _hasPassStartCamPos = true;
                        _sawPassRender = false;
                    }

                    _passWasRunning = true;
                    return;
                }

                // A completed pass just finished rendering into _depthRTs[_activeRenderDepthTexture]
                // at AfterEverything on the previous frame. Require an observed OnPostRender on
                // MasterCamera during the pass so an inactive-camera pass can never pause on an unrendered RT.
                if (gateOn && _passWasRunning && _sawPassRender && objCount == 0 && impCount == 0)
                {
                    Vector3 curCamPos = __instance.MasterCamera.transform.position;
                    Vector3 passCamPos = _hasPassStartCamPos ? _passStartCamPos : curCamPos;
                    float camMoveMeters = ShadowCullMath.ClampDistantCamMoveMeters(Settings.DistantShadowMoveMeters.Value);
                    float movedSqr = (curCamPos - passCamPos).sqrMagnitude;
                    if (!(movedSqr < camMoveMeters * camMoveMeters))
                    {
                        // Pass is already off-center after a long sprint: let vanilla swap and
                        // immediately start a fresh centered pass.
                        _passWasRunning = false;
                        _sawPassRender = false;
                        _hasPassStartCamPos = false;
                        return;
                    }

                    RenderTexture[]? depthRts = GateFields.DepthRts(__instance);
                    List<DistantShadow.CachedParameters>? cache = GateFields.ParamsCache(__instance);
                    CommandBuffer? cmdBuf = GateFields.RenderObjectsCmdBuf(__instance);
                    int renderIdx = GateFields.ActiveRender(__instance);
                    if (depthRts != null && depthRts.Length >= 2 && (uint)renderIdx < (uint)depthRts.Length
                        && IsUnityAlive(depthRts[renderIdx])
                        && depthRts[renderIdx].width == __instance.ShadowPixelsSize
                        && depthRts[renderIdx].height == __instance.ShadowPixelsSize
                        && cache != null && cache.Count >= depthRts.Length
                        && cmdBuf != null
                        && TryGetSunDirection(__instance, out Vector3 sunDir))
                    {
                        GateFields.CurrentBlendTime(__instance) = 0f;
                        float startRender = GateFields.StartRenderTime(__instance);
                        if (startRender > 0f)
                        {
                            float elapsed = Time.time - startRender;
                            GateFields.FullRenderTime(__instance) = elapsed;
                            DistantShadow.LastTimeToUpdateInfo = elapsed;
                            __instance.LastTimeToUpdate = elapsed;
                        }

                        GateFields.ActiveShadowOld(__instance) = GateFields.ActiveShadow(__instance);
                        GateFields.ActiveShadow(__instance) = renderIdx;
                        int nextRender = (renderIdx + 1) % depthRts.Length;
                        GateFields.ActiveRender(__instance) = nextRender;
                        GateFields.CurrentTarget(__instance) = depthRts[nextRender];

                        _idleSunDir = sunDir;
                        _idleCamPos = passCamPos;
                        _passWasRunning = false;
                        _sawPassRender = false;
                        _hasPassStartCamPos = false;
                        _idlePaused = true;
                        objCount = -1;
                        __state = 1;
                    }
                }
            }
            catch (Exception ex)
            {
                RecoverToVanilla(__instance);
                __state = 0;
                RuntimeGate.Fail(Settings.PauseIdleDistantShadows, ex, "DistantShadowIdleGate.UpdatePrefix");
            }
        }

        private static void UpdatePostfix(DistantShadow __instance, byte __state)
        {
            if (__state == 0) return;
            try
            {
                // If method_14() recreated _depthRTs during Update() (e.g. shadow resolution
                // changed), vanilla broke out of sentinel -1 and started a fresh pass itself.
                int objCount = GateFields.ObjectsToRender(__instance);
                if (objCount >= 0)
                {
                    _idlePaused = false;
                    _clearPending = false;
                    _clearCam = null;
                    _startNextFrame = false;
                    _passWasRunning = objCount > 0 || GateFields.ImpostorsToRender(__instance) > 0;
                    if (_passWasRunning && IsUnityAlive(__instance.MasterCamera))
                    {
                        _passStartCamPos = __instance.MasterCamera.transform.position;
                        _hasPassStartCamPos = true;
                    }

                    return;
                }

                CommandBuffer? cmdBuf = GateFields.RenderObjectsCmdBuf(__instance);
                if (cmdBuf == null)
                {
                    RecoverToVanilla(__instance);
                    return;
                }

                if (__state == 1)
                {
                    cmdBuf.Clear();
                    DistantShadow.ObjectsToRenderInfo = 0;
                }
                else if (__state == 2)
                {
                    RenderTexture? target = GateFields.CurrentTarget(__instance);
                    if (!IsUnityAlive(target))
                    {
                        RecoverToVanilla(__instance);
                        return;
                    }

                    cmdBuf.Clear();
                    cmdBuf.SetRenderTarget(target);
                    cmdBuf.ClearRenderTarget(clearDepth: true, clearColor: false, Color.white);
                    DistantShadow.ObjectsToRenderInfo = 0;
                    _clearCam = __instance.MasterCamera;
                    _clearPending = true;
                }
            }
            catch (Exception ex)
            {
                RecoverToVanilla(__instance);
                RuntimeGate.Fail(Settings.PauseIdleDistantShadows, ex, "DistantShadowIdleGate.UpdatePostfix");
            }
        }
    }
}
