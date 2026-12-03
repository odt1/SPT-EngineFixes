using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Comfort.Common;
using EFT.Interactive;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Optimizes BaseLightSystem and LampSystem without Harmony-patching the generic
/// ComponentSystem&lt;T, TS&gt;.Update/Register/Unregister methods: Mono shares one gshared JIT body
/// across all reference-type ComponentSystem&lt;T, TS&gt; instantiations (BaseLightSystem, LampSystem,
/// FlickerSystem, MuzzleSystem, WeaponOverHeatSystem, HoboCullingManager, FloatingObjectManager,
/// BirdCurveBrainSystem), so detouring a closed generic method intercepts unrelated systems and
/// risks gshared crashes.
///
/// Instead, while OptimizeLightSystems is active in raid, a dedicated helper GameObject/MonoBehaviour
/// (and Plugin.Update() via frame-deduplicated Tick()) disables BaseLightSystem and LampSystem and runs:
///   1. BaseLightSystem: hoists Time.deltaTime once outside the loop, replaces per-element try/catch
///      with outer-loop fault isolation, skips already-cleaned-up zero-intensity lights, and skips
///      redundant steady-state AreaLight/TubeLight source-renderer MaterialPropertyBlock writes
///      (with 0-frame reaction to any intensity/color/geometry change and a 1-in-32 refresh).
///   2. LampSystem: partitions registered LampControllers into an active every-frame list (exact
///      TryToInit() match) and 20 steady-state phase buckets keyed by LampController.int_2,
///      visiting only ~1/20 of steady-state lamps per frame while keeping exact 20-frame cadence
///      and 0-frame promotion on LampController.Switch/OnEnable/OnDisable.
/// </summary>
internal static class LightSystemsOpt
{
    private const int LampBuckets = 20;
    private const int BaseLightRefreshMask = 31;

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private struct AreaEntry
    {
        public AreaLight Light;
        public float Intensity;
        public float SourceR;
        public float SourceG;
        public float SourceB;
        public float SourceA;
        public float Angle;
        public bool RenderSource;
        public byte State; // 0 = unverified, 1 = verified steady active (> 0), 2 = verified steady off (<= 0, cleaned up)
    }

    private struct TubeEntry
    {
        public TubeLight Light;
        public float Intensity;
        public float SourceR;
        public float SourceG;
        public float SourceB;
        public float SourceA;
        public float Length;
        public float Radius;
        public float Range;
        public bool RenderSource;
        public byte State; // 0 = unverified, 1 = verified steady active (> 0), 2 = verified steady off (<= 0, cleaned up)
    }

    private readonly struct LampSlot
    {
        public readonly int Bucket; // -1 = ActiveLamps, 0..19 = Buckets[Bucket]
        public readonly int Index;

        public LampSlot(int bucket, int index)
        {
            Bucket = bucket;
            Index = index;
        }
    }

    // Verified against decompiled EFT 0.16.9.40743 (SPT 4.1.6) Assembly-CSharp and mscorlib.
    private static class Fields
    {
        internal static readonly AccessTools.FieldRef<ComponentSystem<BaseLight, BaseLightSystem>, List<BaseLight>?> BaseLightComponents =
            AccessTools.FieldRefAccess<ComponentSystem<BaseLight, BaseLightSystem>, List<BaseLight>?>("Components");

        internal static readonly AccessTools.FieldRef<List<BaseLight>, int> BaseLightListVersion =
            AccessTools.FieldRefAccess<List<BaseLight>, int>("_version");

        internal static readonly AccessTools.FieldRef<ComponentSystem<LampController, LampSystem>, List<LampController>?> LampComponents =
            AccessTools.FieldRefAccess<ComponentSystem<LampController, LampSystem>, List<LampController>?>("Components");

        internal static readonly AccessTools.FieldRef<List<LampController>, int> LampListVersion =
            AccessTools.FieldRefAccess<List<LampController>, int>("_version");

        internal static readonly AccessTools.FieldRef<AreaLight, Vector3> AreaSize =
            AccessTools.FieldRefAccess<AreaLight, Vector3>("vector3_0");

        internal static readonly AccessTools.FieldRef<AreaLight, Vector3> AreaLastSize =
            AccessTools.FieldRefAccess<AreaLight, Vector3>("vector3_1");

        internal static readonly AccessTools.FieldRef<AreaLight, float> AreaCurrentAngle =
            AccessTools.FieldRefAccess<AreaLight, float>("m_CurrentAngle");

        internal static readonly AccessTools.FieldRef<AreaLight, bool> AreaInitialized =
            AccessTools.FieldRefAccess<AreaLight, bool>("bool_0");

        internal static readonly AccessTools.FieldRef<AreaLight, bool> AreaHasCameras =
            AccessTools.FieldRefAccess<AreaLight, bool>("bool_5");

        internal static readonly AccessTools.FieldRef<AreaLight, Material[]?> AreaSourceMaterials =
            AccessTools.FieldRefAccess<AreaLight, Material[]?>("m_SourceMaterials");

        internal static readonly AccessTools.FieldRef<AreaLight, MaterialPropertyBlock?> AreaProps =
            AccessTools.FieldRefAccess<AreaLight, MaterialPropertyBlock?>("m_props");

        internal static readonly AccessTools.FieldRef<TubeLight, bool> TubeInitialized =
            AccessTools.FieldRefAccess<TubeLight, bool>("m_Initialized");

        internal static readonly AccessTools.FieldRef<TubeLight, float> TubeLastLength =
            AccessTools.FieldRefAccess<TubeLight, float>("m_LastLength");

        internal static readonly AccessTools.FieldRef<TubeLight, float> TubeLastRadius =
            AccessTools.FieldRefAccess<TubeLight, float>("_lastRadius");

        internal static readonly AccessTools.FieldRef<TubeLight, float> TubeLastRange =
            AccessTools.FieldRefAccess<TubeLight, float>("_lastRange");

        internal static readonly AccessTools.FieldRef<TubeLight, bool> TubeLastRenderSource =
            AccessTools.FieldRefAccess<TubeLight, bool>("_lastRenderSource");

        internal static readonly AccessTools.FieldRef<TubeLight, Material[]?> TubeSourceMaterials =
            AccessTools.FieldRefAccess<TubeLight, Material[]?>("m_SourceMaterials");

        internal static readonly AccessTools.FieldRef<TubeLight, MaterialPropertyBlock?> TubeProps =
            AccessTools.FieldRefAccess<TubeLight, MaterialPropertyBlock?>("m_props");

        internal static readonly AccessTools.FieldRef<TubeLight, Dictionary<Camera, CommandBuffer>?> TubeCameras =
            AccessTools.FieldRefAccess<TubeLight, Dictionary<Camera, CommandBuffer>?>("m_Cameras");

        internal static readonly AccessTools.FieldRef<LampController, int> LampPhase =
            AccessTools.FieldRefAccess<LampController, int>("int_2");

        internal static readonly AccessTools.FieldRef<LampController, int> LampCounter =
            AccessTools.FieldRefAccess<LampController, int>("int_3");

        internal static void EnsureBound()
        {
            _ = BaseLightComponents;
            _ = BaseLightListVersion;
            _ = LampComponents;
            _ = LampListVersion;
            _ = AreaSize;
            _ = AreaLastSize;
            _ = AreaCurrentAngle;
            _ = AreaInitialized;
            _ = AreaHasCameras;
            _ = AreaSourceMaterials;
            _ = AreaProps;
            _ = TubeInitialized;
            _ = TubeLastLength;
            _ = TubeLastRadius;
            _ = TubeLastRange;
            _ = TubeLastRenderSource;
            _ = TubeSourceMaterials;
            _ = TubeProps;
            _ = TubeCameras;
            _ = LampPhase;
            _ = LampCounter;
        }
    }

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _boundOk;
    private static LightSystemsDriver? _driver;
    private static GameObject? _ownedHost;
    private static int _lastTickFrame = -1;

    private static BaseLightSystem? _ownedBaseLightSystem;
    private static bool _baseLightOwned;
    private static bool _baseLightTracked;
    private static List<BaseLight>? _lastBaseLightList;
    private static int _lastBaseLightListVersion = -1;
    private static int _lastBaseLightCount;
    private static AreaEntry[] _areaEntries = Array.Empty<AreaEntry>();
    private static int _areaCount;
    private static TubeEntry[] _tubeEntries = Array.Empty<TubeEntry>();
    private static int _tubeCount;
    private static BaseLight[] _otherLights = Array.Empty<BaseLight>();
    private static int _otherCount;
    private static int _baseLightTick;

    private static LampSystem? _ownedLampSystem;
    private static bool _lampOwned;
    private static bool _lampTracked;
    private static bool _updatingLamps;
    private static List<LampController>? _lastLampList;
    private static int _lastLampListVersion = -1;
    private static int _lampTick;

    private static readonly List<LampController>[] Buckets = CreateBuckets();
    private static readonly List<LampController> ActiveLamps = new(64);
    private static readonly Dictionary<LampController, LampSlot> LampSlots = new(512, ReferenceComparer<LampController>.Instance);
    private static readonly List<LampController> PendingDemote = new(32);
    private static readonly List<LampController> PendingPromote = new(32);
    private static readonly List<LampController> DeferredReclassify = new(16);
    private static readonly HashSet<LampController> DisabledDuringUpdate = new(ReferenceComparer<LampController>.Instance);

    private static List<LampController>[] CreateBuckets()
    {
        var buckets = new List<LampController>[LampBuckets];
        for (int i = 0; i < LampBuckets; i++) buckets[i] = new List<LampController>(64);
        return buckets;
    }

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
    private static bool IsFeatureEnabled()
    {
        return _boundOk
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.OptimizeLightSystems);
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;

        try
        {
            // Bind all private fields upfront: if a game update renames one, mark unavailable
            // cleanly without installing patches or taking over either system.
            Fields.EnsureBound();

            MethodInfo? mSwitch = AccessTools.Method(typeof(LampController), nameof(LampController.Switch), new[] { typeof(Turnable.EState) });
            MethodInfo? mOnEnable = AccessTools.Method(typeof(LampController), nameof(LampController.OnEnable), Type.EmptyTypes);
            MethodInfo? mOnDisable = AccessTools.Method(typeof(LampController), nameof(LampController.OnDisable), Type.EmptyTypes);

            if (mSwitch == null || mOnEnable == null || mOnDisable == null)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeLightSystems, "LampController target method missing");
                _initialized = true;
                return;
            }

            // Non-generic LampController hooks only (zero Mono gshared generic patches).
            harmony.Patch(mSwitch, postfix: new HarmonyMethod(typeof(LightSystemsOpt), nameof(LampSwitchPostfix)));
            harmony.Patch(mOnEnable, postfix: new HarmonyMethod(typeof(LightSystemsOpt), nameof(LampOnEnablePostfix)));
            harmony.Patch(mOnDisable, postfix: new HarmonyMethod(typeof(LightSystemsOpt), nameof(LampOnDisablePostfix)));

            _boundOk = true;
            EnsureDriver();
            _initialized = true;
        }
        catch (Exception ex)
        {
            _boundOk = false;
            RuntimeGate.MarkUnavailable(Settings.OptimizeLightSystems, ex.Message);
            _initialized = true;
        }
    }

    public static void Apply()
    {
        if (!_initialized || !_boundOk)
            return;

        if (!IsFeatureEnabled())
        {
            Reset();
            return;
        }

        EnsureDriver();
    }

    public static void Tick()
    {
        if (!_initialized || !_boundOk)
            return;

        int frame = Time.frameCount;
        if (frame == _lastTickFrame)
            return;
        _lastTickFrame = frame;

        if (!IsFeatureEnabled() || !RuntimeGate.InRaid)
        {
            if (_baseLightOwned || _lampOwned || _lampTracked || _baseLightTracked)
            {
                Reset();
            }

            return;
        }

        try
        {
            TickBaseLightSystem();
            TickLampSystem();
        }
        catch (Exception ex)
        {
            Reset();
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "LightSystemsOpt.Tick");
        }
    }

    public static void OnRaidEnd()
    {
        _lastTickFrame = -1;
        Reset();
    }

    public static void Reset()
    {
        _updatingLamps = false;
        RestoreSystems();
        ClearBaseLightCache();
        ClearLampTracking();
    }

    public static void Shutdown()
    {
        Reset();
        _lastTickFrame = -1;

        LightSystemsDriver? driver = _driver;
        _driver = null;
        if (IsUnityAlive(driver))
        {
            UnityEngine.Object.Destroy(driver);
        }

        GameObject? host = _ownedHost;
        _ownedHost = null;
        if (IsUnityAlive(host))
        {
            UnityEngine.Object.Destroy(host);
        }

        _boundOk = false;
        _initialized = false;
    }

    private static void EnsureDriver()
    {
        if (IsUnityAlive(_driver))
            return;

        GameObject? host = _ownedHost;
        if (!IsUnityAlive(host))
        {
            host = new GameObject("EngineFixes Light Systems") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(host);
            _ownedHost = host;
        }

        _driver = host!.AddComponent<LightSystemsDriver>();
    }

    private static void RestoreSystems()
    {
        if (_baseLightOwned)
        {
            if (IsUnityAlive(_ownedBaseLightSystem))
            {
                _ownedBaseLightSystem!.enabled = true;
            }

            _ownedBaseLightSystem = null;
            _baseLightOwned = false;
        }

        if (_lampOwned)
        {
            if (IsUnityAlive(_ownedLampSystem))
            {
                _ownedLampSystem!.enabled = true;
            }

            _ownedLampSystem = null;
            _lampOwned = false;
        }
    }

    private static void ClearBaseLightCache()
    {
        if (_areaEntries.Length > 0) Array.Clear(_areaEntries, 0, _areaEntries.Length);
        _areaCount = 0;

        if (_tubeEntries.Length > 0) Array.Clear(_tubeEntries, 0, _tubeEntries.Length);
        _tubeCount = 0;

        if (_otherLights.Length > 0) Array.Clear(_otherLights, 0, _otherLights.Length);
        _otherCount = 0;

        _baseLightTracked = false;
        _lastBaseLightList = null;
        _lastBaseLightListVersion = -1;
        _lastBaseLightCount = 0;
    }

    private static void ClearLampTracking()
    {
        _lampTracked = false;
        _lastLampList = null;
        _lastLampListVersion = -1;
        ActiveLamps.Clear();
        LampSlots.Clear();
        PendingDemote.Clear();
        PendingPromote.Clear();
        DeferredReclassify.Clear();
        DisabledDuringUpdate.Clear();
        for (int i = 0; i < LampBuckets; i++) Buckets[i].Clear();
    }

    private sealed class LightSystemsDriver : MonoBehaviour
    {
        private void Update() => Tick();

        private void OnDestroy() => Reset();
    }

    private static void TickBaseLightSystem()
    {
        BaseLightSystem? system = Singleton<IComponentSystem<BaseLight>>.Instantiated
            ? Singleton<IComponentSystem<BaseLight>>.Instance as BaseLightSystem
            : null;

        if (!IsUnityAlive(system))
        {
            if (_baseLightOwned)
            {
                _ownedBaseLightSystem = null;
                _baseLightOwned = false;
            }

            ClearBaseLightCache();
            return;
        }

        if (!_baseLightOwned || !ReferenceEquals(_ownedBaseLightSystem, system))
        {
            if (IsUnityAlive(_ownedBaseLightSystem))
            {
                _ownedBaseLightSystem!.enabled = true;
            }

            _ownedBaseLightSystem = null;
            _baseLightOwned = false;
            ClearBaseLightCache();

            // Never hijack an externally disabled system (or re-enable it later on Reset).
            if (!system!.enabled) return;

            system.enabled = false;
            _ownedBaseLightSystem = system;
            _baseLightOwned = true;
        }
        else if (system!.enabled)
        {
            system.enabled = false;
        }

        if (!system.gameObject.activeInHierarchy || !system.HasUpdate) return;
        List<BaseLight>? components = Fields.BaseLightComponents(system);
        if (components is null || components.Count == 0)
        {
            if (_baseLightTracked) ClearBaseLightCache();
            return;
        }

        int count = components.Count;
        int version = Fields.BaseLightListVersion(components);
        if (!_baseLightTracked || !ReferenceEquals(components, _lastBaseLightList) || version != _lastBaseLightListVersion)
        {
            if (_baseLightTracked &&
                ReferenceEquals(components, _lastBaseLightList) &&
                version == _lastBaseLightListVersion + 1 &&
                count == _lastBaseLightCount + 1)
            {
                AppendBaseLight(components[count - 1]);
                _lastBaseLightListVersion = version;
                _lastBaseLightCount = count;
            }
            else
            {
                RebuildBaseLights(components, version);
            }
        }

        if (_areaCount == 0 && _tubeCount == 0 && _otherCount == 0) return;

        // Hoist Time.deltaTime once outside the loop (vanilla called it per BaseLight).
        float dt = Time.deltaTime;
        int tick = _baseLightTick++;

        if (_areaCount > 0) UpdateAreaLights(dt, tick);
        if (_tubeCount > 0) UpdateTubeLights(dt, tick);
        if (_otherCount > 0) UpdateOtherBaseLights(dt);
    }

    private static void AppendBaseLight(BaseLight? light)
    {
        if (!IsUnityAlive(light)) return;

        if (light is AreaLight area)
        {
            if (_areaCount >= _areaEntries.Length)
            {
                Array.Resize(ref _areaEntries, Math.Max(64, _areaEntries.Length * 2));
            }

            _areaEntries[_areaCount++] = new AreaEntry { Light = area };
            return;
        }

        if (light is TubeLight tube)
        {
            if (_tubeCount >= _tubeEntries.Length)
            {
                Array.Resize(ref _tubeEntries, Math.Max(32, _tubeEntries.Length * 2));
            }

            _tubeEntries[_tubeCount++] = new TubeEntry { Light = tube };
            return;
        }

        if (_otherCount >= _otherLights.Length)
        {
            Array.Resize(ref _otherLights, Math.Max(8, _otherLights.Length * 2));
        }

        _otherLights[_otherCount++] = light!;
    }

    private static void RebuildBaseLights(List<BaseLight> components, int version)
    {
        int prevArea = _areaCount;
        int prevTube = _tubeCount;
        int prevOther = _otherCount;
        _areaCount = 0;
        _tubeCount = 0;
        _otherCount = 0;

        int count = components.Count;
        for (int i = 0; i < count; i++)
        {
            AppendBaseLight(components[i]);
        }

        if (_areaCount < prevArea) Array.Clear(_areaEntries, _areaCount, prevArea - _areaCount);
        if (_tubeCount < prevTube) Array.Clear(_tubeEntries, _tubeCount, prevTube - _tubeCount);
        if (_otherCount < prevOther) Array.Clear(_otherLights, _otherCount, prevOther - _otherCount);

        _lastBaseLightList = components;
        _lastBaseLightListVersion = version;
        _lastBaseLightCount = count;
        _baseLightTracked = true;
    }

    private static void UpdateAreaLights(float dt, int tick)
    {
        AreaEntry[] entries = _areaEntries;
        int count = _areaCount;
        int i = 0;
        while (i < count)
        {
            try
            {
                for (; i < count; i++)
                {
                    ref AreaEntry entry = ref entries[i];
                    AreaLight area = entry.Light;
                    float intensity = area.m_Intensity;
                    byte state = entry.State;

                    if (((i + tick) & BaseLightRefreshMask) != 0)
                    {
                        if (state == 2)
                        {
                            if (intensity <= 0f) continue;
                        }
                        else if (state == 1)
                        {
                            if (intensity == entry.Intensity &&
                                area.m_RenderSource == entry.RenderSource &&
                                area.m_Angle == entry.Angle &&
                                area.m_SourceColor.r == entry.SourceR &&
                                area.m_SourceColor.g == entry.SourceG &&
                                area.m_SourceColor.b == entry.SourceB &&
                                area.m_SourceColor.a == entry.SourceA)
                            {
                                continue;
                            }
                        }
                    }

                    RefreshAreaLight(ref entry, area, dt);
                }
            }
            catch (Exception ex)
            {
                // Preserve vanilla ComponentSystem.Update per-component fault isolation.
                Debug.LogException(ex);
                i++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RefreshAreaLight(ref AreaEntry entry, AreaLight area, float dt)
    {
        if (!IsUnityAlive(area))
        {
            entry.State = 0;
            _lastBaseLightListVersion = -1;
            return;
        }

        if (area.m_Intensity <= 0f)
        {
            if (!Fields.AreaHasCameras(area))
            {
                entry.State = 2;
                return;
            }

            entry.State = 0;
            area.ManualUpdate(dt);
            if (area.m_Intensity <= 0f && !Fields.AreaHasCameras(area)) entry.State = 2;
            return;
        }

        entry.State = 0;
        area.ManualUpdate(dt);
        if (area.m_Intensity > 0f &&
            area.enabled &&
            area.gameObject.activeInHierarchy &&
            Fields.AreaInitialized(area) &&
            Fields.AreaSize(area).Equals(Fields.AreaLastSize(area)) &&
            Math.Abs(area.m_Angle - Fields.AreaCurrentAngle(area)) < 0.01f &&
            Fields.AreaSourceMaterials(area) is { } areaMats &&
            (area.m_RenderSource ? areaMats.Length != 0 && Fields.AreaProps(area) is not null : areaMats.Length == 0))
        {
            entry.Intensity = area.m_Intensity;
            entry.RenderSource = area.m_RenderSource;
            entry.Angle = area.m_Angle;
            entry.SourceR = area.m_SourceColor.r;
            entry.SourceG = area.m_SourceColor.g;
            entry.SourceB = area.m_SourceColor.b;
            entry.SourceA = area.m_SourceColor.a;
            entry.State = 1;
        }
    }

    private static void UpdateTubeLights(float dt, int tick)
    {
        TubeEntry[] entries = _tubeEntries;
        int count = _tubeCount;
        int i = 0;
        while (i < count)
        {
            try
            {
                for (; i < count; i++)
                {
                    ref TubeEntry entry = ref entries[i];
                    TubeLight tube = entry.Light;
                    float intensity = tube.m_Intensity;
                    byte state = entry.State;

                    if (((i + tick) & BaseLightRefreshMask) != 0)
                    {
                        if (state == 2)
                        {
                            if (intensity <= 0f) continue;
                        }
                        else if (state == 1)
                        {
                            if (intensity == entry.Intensity &&
                                tube.m_RenderSource == entry.RenderSource &&
                                tube.m_Length == entry.Length &&
                                tube.m_Radius == entry.Radius &&
                                tube.m_Range == entry.Range &&
                                tube.m_SourceColor.r == entry.SourceR &&
                                tube.m_SourceColor.g == entry.SourceG &&
                                tube.m_SourceColor.b == entry.SourceB &&
                                tube.m_SourceColor.a == entry.SourceA)
                            {
                                continue;
                            }
                        }
                    }

                    RefreshTubeLight(ref entry, tube, dt);
                }
            }
            catch (Exception ex)
            {
                // Preserve vanilla ComponentSystem.Update per-component fault isolation.
                Debug.LogException(ex);
                i++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RefreshTubeLight(ref TubeEntry entry, TubeLight tube, float dt)
    {
        if (!IsUnityAlive(tube))
        {
            entry.State = 0;
            _lastBaseLightListVersion = -1;
            return;
        }

        if (tube.m_Intensity <= 0f)
        {
            if (Fields.TubeCameras(tube) is { Count: 0 })
            {
                entry.State = 2;
                return;
            }

            entry.State = 0;
            tube.ManualUpdate(dt);
            if (tube.m_Intensity <= 0f && Fields.TubeCameras(tube) is { Count: 0 }) entry.State = 2;
            return;
        }

        entry.State = 0;
        tube.ManualUpdate(dt);
        bool renderSource = tube.renderSource;
        if (tube.m_Intensity > 0f &&
            Fields.TubeInitialized(tube) &&
            Math.Abs(tube.m_Length - Fields.TubeLastLength(tube)) <= 0.01f &&
            Math.Abs(tube.m_Radius - Fields.TubeLastRadius(tube)) <= 0.01f &&
            Math.Abs(tube.m_Range - Fields.TubeLastRange(tube)) <= 0.01f &&
            renderSource == Fields.TubeLastRenderSource(tube) &&
            Fields.TubeSourceMaterials(tube) is { } tubeMats &&
            (renderSource ? tubeMats.Length != 0 && Fields.TubeProps(tube) is not null : tubeMats.Length == 0))
        {
            entry.Intensity = tube.m_Intensity;
            entry.RenderSource = tube.m_RenderSource;
            entry.Length = tube.m_Length;
            entry.Radius = tube.m_Radius;
            entry.Range = tube.m_Range;
            entry.SourceR = tube.m_SourceColor.r;
            entry.SourceG = tube.m_SourceColor.g;
            entry.SourceB = tube.m_SourceColor.b;
            entry.SourceA = tube.m_SourceColor.a;
            entry.State = 1;
        }
    }

    private static void UpdateOtherBaseLights(float dt)
    {
        BaseLight[] others = _otherLights;
        int count = _otherCount;
        int i = 0;
        while (i < count)
        {
            try
            {
                for (; i < count; i++)
                {
                    BaseLight light = others[i];
                    if (!IsUnityAlive(light))
                    {
                        _lastBaseLightListVersion = -1;
                        continue;
                    }

                    // Unknown BaseLight subclass: run unconditionally with the hoisted deltaTime.
                    light.ManualUpdate(dt);
                }
            }
            catch (Exception ex)
            {
                // Preserve vanilla ComponentSystem.Update per-component fault isolation.
                Debug.LogException(ex);
                i++;
            }
        }
    }

    private static void TickLampSystem()
    {
        LampSystem? system = Singleton<IComponentSystem<LampController>>.Instantiated
            ? Singleton<IComponentSystem<LampController>>.Instance as LampSystem
            : null;

        if (!IsUnityAlive(system))
        {
            if (_lampOwned)
            {
                _ownedLampSystem = null;
                _lampOwned = false;
            }

            if (_lampTracked || LampSlots.Count > 0) ClearLampTracking();
            return;
        }

        if (!_lampOwned || !ReferenceEquals(_ownedLampSystem, system))
        {
            if (IsUnityAlive(_ownedLampSystem))
            {
                _ownedLampSystem!.enabled = true;
            }

            _ownedLampSystem = null;
            _lampOwned = false;
            ClearLampTracking();

            // Never hijack an externally disabled system (or re-enable it later on Reset).
            if (!system!.enabled) return;

            system.enabled = false;
            _ownedLampSystem = system;
            _lampOwned = true;
        }
        else if (system!.enabled)
        {
            system.enabled = false;
        }

        if (!system.gameObject.activeInHierarchy || !system.HasUpdate) return;
        List<LampController>? components = Fields.LampComponents(system);
        if (components is null)
        {
            if (_lampTracked || LampSlots.Count > 0) ClearLampTracking();
            return;
        }

        int version = Fields.LampListVersion(components);
        if (!_lampTracked || !ReferenceEquals(components, _lastLampList) || version != _lastLampListVersion)
        {
            RebuildLampBuckets(components, version);
        }

        if (LampSlots.Count == 0) return;

        int bucketIndex = _lampTick;
        _lampTick = (bucketIndex + 1) % LampBuckets;
        List<LampController> bucket = Buckets[bucketIndex];

        _updatingLamps = true;
        try
        {
            // 1. Active every-frame lamps (TryToInit() == true).
            int activeCount = ActiveLamps.Count;
            int i = 0;
            while (i < activeCount)
            {
                try
                {
                    for (; i < activeCount; i++)
                    {
                        LampController lamp = ActiveLamps[i];
                        if (!IsUnityAlive(lamp))
                        {
                            _lastLampListVersion = -1;
                            continue;
                        }

                        if (DisabledDuringUpdate.Count > 0 && DisabledDuringUpdate.Contains(lamp)) continue;

                        lamp.ManualUpdate();
                        if (!NeedsEveryFrame(lamp)) PendingDemote.Add(lamp);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                    i++;
                }
            }

            // 2. Steady-state lamps assigned to this frame's 1/20 bucket.
            int bucketCount = bucket.Count;
            i = 0;
            while (i < bucketCount)
            {
                try
                {
                    for (; i < bucketCount; i++)
                    {
                        LampController lamp = bucket[i];
                        if (!IsUnityAlive(lamp))
                        {
                            _lastLampListVersion = -1;
                            continue;
                        }

                        if (DisabledDuringUpdate.Count > 0 && DisabledDuringUpdate.Contains(lamp)) continue;

                        // Sync int_3 so LampController.ManualUpdate()'s (int_3 + 1) % 20 lands on int_2.
                        int phase = Fields.LampPhase(lamp);
                        Fields.LampCounter(lamp) = phase > 0 && phase < LampBuckets ? phase - 1 : LampBuckets - 1;
                        lamp.ManualUpdate();
                        if (NeedsEveryFrame(lamp)) PendingPromote.Add(lamp);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                    i++;
                }
            }
        }
        finally
        {
            _updatingLamps = false;
            FlushPendingLampTransitions();
        }
    }

    private static void FlushPendingLampTransitions()
    {
        if (!_lampTracked)
        {
            PendingDemote.Clear();
            PendingPromote.Clear();
            DeferredReclassify.Clear();
            DisabledDuringUpdate.Clear();
            return;
        }

        if (DisabledDuringUpdate.Count > 0)
        {
            foreach (LampController lamp in DisabledDuringUpdate) RemoveLamp(lamp);
            DisabledDuringUpdate.Clear();
        }

        for (int i = 0; i < PendingDemote.Count; i++) ReclassifyLamp(PendingDemote[i]);
        PendingDemote.Clear();

        for (int i = 0; i < PendingPromote.Count; i++) ReclassifyLamp(PendingPromote[i]);
        PendingPromote.Clear();

        for (int i = 0; i < DeferredReclassify.Count; i++) ReclassifyLamp(DeferredReclassify[i]);
        DeferredReclassify.Clear();
    }

    private static void RebuildLampBuckets(List<LampController> components, int version)
    {
        ActiveLamps.Clear();
        LampSlots.Clear();
        PendingDemote.Clear();
        PendingPromote.Clear();
        DeferredReclassify.Clear();
        DisabledDuringUpdate.Clear();
        for (int b = 0; b < LampBuckets; b++) Buckets[b].Clear();

        for (int i = 0; i < components.Count; i++)
        {
            LampController lamp = components[i];
            if (!IsUnityAlive(lamp)) continue;
            AddLamp(lamp);
        }

        _lastLampList = components;
        _lastLampListVersion = version;
        _lampTracked = true;
    }

    // Exact match to LampController.TryToInit() (LampController.cs:696-719), including NaN semantics.
    private static bool NeedsEveryFrame(LampController lamp) => lamp.LampState switch
    {
        Turnable.EState.TurningOn => lamp.TurningOnFlickering > 0f,
        Turnable.EState.TurningOff => !(lamp.TurningOffFlickering <= 0f),
        Turnable.EState.ConstantFlickering => true,
        Turnable.EState.SmoothOff => true,
        _ => false,
    };

    private static int BucketOf(LampController lamp)
    {
        int phase = Fields.LampPhase(lamp);
        return (uint)phase < LampBuckets ? phase : 0;
    }

    private static void AddLamp(LampController lamp)
    {
        if (LampSlots.ContainsKey(lamp))
        {
            ReclassifyLamp(lamp);
            return;
        }

        if (NeedsEveryFrame(lamp))
        {
            int index = ActiveLamps.Count;
            ActiveLamps.Add(lamp);
            LampSlots[lamp] = new LampSlot(-1, index);
        }
        else
        {
            int bucket = BucketOf(lamp);
            List<LampController> list = Buckets[bucket];
            int index = list.Count;
            list.Add(lamp);
            LampSlots[lamp] = new LampSlot(bucket, index);
        }
    }

    private static void RemoveLamp(LampController lamp)
    {
        if (!LampSlots.TryGetValue(lamp, out LampSlot slot)) return;
        LampSlots.Remove(lamp);

        List<LampController> list = slot.Bucket < 0 ? ActiveLamps : Buckets[slot.Bucket];
        int lastIndex = list.Count - 1;
        if (slot.Index < lastIndex)
        {
            LampController moved = list[lastIndex];
            list[slot.Index] = moved;
            LampSlots[moved] = new LampSlot(slot.Bucket, slot.Index);
        }

        list.RemoveAt(lastIndex);
    }

    private static void ReclassifyLamp(LampController lamp)
    {
        if (!LampSlots.TryGetValue(lamp, out LampSlot slot)) return;

        int wantBucket = NeedsEveryFrame(lamp) ? -1 : BucketOf(lamp);
        if (slot.Bucket == wantBucket) return;

        List<LampController> oldList = slot.Bucket < 0 ? ActiveLamps : Buckets[slot.Bucket];
        int lastIndex = oldList.Count - 1;
        if (slot.Index < lastIndex)
        {
            LampController moved = oldList[lastIndex];
            oldList[slot.Index] = moved;
            LampSlots[moved] = new LampSlot(slot.Bucket, slot.Index);
        }

        oldList.RemoveAt(lastIndex);

        List<LampController> newList = wantBucket < 0 ? ActiveLamps : Buckets[wantBucket];
        int newIndex = newList.Count;
        newList.Add(lamp);
        LampSlots[lamp] = new LampSlot(wantBucket, newIndex);
    }

    private static void LampSwitchPostfix(LampController __instance)
    {
        if (!_lampTracked || __instance is null) return;

        try
        {
            if (_updatingLamps)
            {
                DeferredReclassify.Add(__instance);
                return;
            }

            ReclassifyLamp(__instance);
        }
        catch (Exception ex)
        {
            Reset();
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "LampController.Switch");
        }
    }

    private static void LampOnEnablePostfix(LampController __instance)
    {
        if (!_lampTracked || __instance is null) return;

        if (_updatingLamps)
        {
            if (DisabledDuringUpdate.Count > 0) DisabledDuringUpdate.Remove(__instance);
            return;
        }

        if (_lastLampList is null) return;

        try
        {
            int version = Fields.LampListVersion(_lastLampList);
            if (version == _lastLampListVersion + 1 &&
                !LampSlots.ContainsKey(__instance) &&
                LampSlots.Count + 1 == _lastLampList.Count)
            {
                AddLamp(__instance);
                _lastLampListVersion = version;
            }
        }
        catch (Exception ex)
        {
            Reset();
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "LampController.OnEnable");
        }
    }

    private static void LampOnDisablePostfix(LampController __instance)
    {
        if (!_lampTracked || __instance is null) return;

        if (_updatingLamps)
        {
            DisabledDuringUpdate.Add(__instance);
            _lastLampListVersion = -1;
            return;
        }

        if (_lastLampList is null) return;

        try
        {
            int version = Fields.LampListVersion(_lastLampList);
            if (version == _lastLampListVersion + 1 &&
                LampSlots.ContainsKey(__instance) &&
                LampSlots.Count - 1 == _lastLampList.Count)
            {
                RemoveLamp(__instance);
                _lastLampListVersion = version;
            }
        }
        catch (Exception ex)
        {
            Reset();
            RuntimeGate.Fail(Settings.OptimizeLightSystems, ex, "LampController.OnDisable");
        }
    }
}
