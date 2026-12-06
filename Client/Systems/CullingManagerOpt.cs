using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using EFT;
using EFT.CameraControl;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Unity.Jobs;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Optimizes CullingManager.Update, CullingManager.ScheduleCullingJobs, and CullingManager.CullingJob.Execute
/// with exact EFT 0.16.9 parity and zero visual regressions:
///
/// 1. Lossless double-buffered dirty-slot visibility pass &amp; concrete dispatch:
///    CullingJob worker threads record only slots whose visibility changed (co.IsVisible != want)
///    or whose InOpticFructum flag was set, and SetAutocullVisibility records slots in O(1), so
///    CullingManager.Update drains only dirty slots (plus a 1/64 rotating reconciliation slice for
///    external mutations) instead of scanning all ~10,000 objects every frame.
///    Any unknown ICullable or third-party CullingObject subclass falls back to full vanilla dispatch.
///
/// 2. 20-bucket CustomUpdate for lights:
///    CullingLightObject (including CullingLightObjectInverse) and CullingAdvancedLightObject only
///    run real work once every 20 frames; bucketing them into 20 dense lists visits 1/20 per frame
///    with exact initial phase and zero drift.
///
/// 3. Dense flat-array, hoisted-plane, short-circuited CullingJob + single-camera stationary skip.
/// </summary>
internal static class CullingManagerOpt
{
    public const int LightBucketCount = 20;
    private const float PositionEpsilonSqr = 1e-8f;
    private const float RotationDotThreshold = 1f - 1e-7f;
    private const float ProjectionEpsilon = 1e-6f;
    private const int MaxImmediateObjectErrorLogs = 5;
    private const float ObjectErrorLogIntervalSeconds = 30f;
    private const int DirtyBufferCapacity = 4096;
    private const int ReconcileDivisor = 64;

    private enum SlotKind : byte
    {
        None = 0,
        Light = 1,
        AdvancedLight = 2,
        PlainObject = 3,
        Follower = 4,
        Other = 5,
    }

    // Immutable per-snapshot payload read by CullingJob worker threads.
    private sealed class JobSnapshot
    {
        public readonly CullingManager Manager;
        public readonly CullingManager.CullingObjectData[] ObjectsData;
        public readonly BoundingSphere[] Spheres;
        public readonly int[] Indices;
        public readonly CullingObject?[] Objects;
        public readonly int Count;

        public JobSnapshot(
            CullingManager manager,
            CullingManager.CullingObjectData[] objectsData,
            BoundingSphere[] spheres,
            int[] indices,
            CullingObject?[] objects,
            int count)
        {
            Manager = manager;
            ObjectsData = objectsData;
            Spheres = spheres;
            Indices = indices;
            Objects = objects;
            Count = count;
        }
    }

    // Resolved in Init() before any patch is applied so a renamed field disables cleanly.
    private static class Fields
    {
        internal static readonly AccessTools.FieldRef<CullingManager, CullingManager.CullingObjectData[]> ObjectsData =
            AccessTools.FieldRefAccess<CullingManager, CullingManager.CullingObjectData[]>("_objectsData");

        internal static readonly AccessTools.FieldRef<CullingManager, BoundingSphere[]> Spheres =
            AccessTools.FieldRefAccess<CullingManager, BoundingSphere[]>("_spheres");

        internal static readonly AccessTools.FieldRef<CullingManager, List<int>> ActiveSpheresIndices =
            AccessTools.FieldRefAccess<CullingManager, List<int>>("_activeSpheresIndices");

        internal static readonly AccessTools.FieldRef<CullingManager, List<JobHandle>> CullingJobs =
            AccessTools.FieldRefAccess<CullingManager, List<JobHandle>>("_cullingJobs");

        internal static readonly AccessTools.FieldRef<CullingObject, Vector3> SafeMultithreadedPosition =
            AccessTools.FieldRefAccess<CullingObject, Vector3>("_safeMultithreadedPosition");

        internal static readonly AccessTools.FieldRef<CullingLightObject, int> LightUpdateIndex =
            AccessTools.FieldRefAccess<CullingLightObject, int>("_updateIndex");

        internal static readonly AccessTools.FieldRef<CullingLightObject, int> LightCurrentUpdateIndex =
            AccessTools.FieldRefAccess<CullingLightObject, int>("_currentUpdateIndex");

        internal static readonly AccessTools.FieldRef<CullingAdvancedLightObject, int> AdvLightUpdateIndex =
            AccessTools.FieldRefAccess<CullingAdvancedLightObject, int>("_updateIndex");

        internal static readonly AccessTools.FieldRef<CullingAdvancedLightObject, int> AdvLightCurrentUpdateIndex =
            AccessTools.FieldRefAccess<CullingAdvancedLightObject, int>("_currentUpdateIndex");
    }

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static volatile bool _gateEnabled;
    private static bool _wasActive;
    private static CullingManager? _boundManager;

    private static volatile bool _activeDirty = true;
    private static volatile bool _lastJobValid;
    private static volatile JobSnapshot? _jobSnapshot;
    private static int _generation;
    private static int _lastJobGeneration;

    // Main-thread dense caches built only when _activeDirty is true.
    private static int _activeCount;

    private static int[] _knownIndices = Array.Empty<int>();
    private static CullingObject[] _knownObjects = Array.Empty<CullingObject>();
    private static int _knownCount;

    private static int[] _otherIndices = Array.Empty<int>();
    private static int _otherCount;

    private static CullingObject[] _plainObjects = Array.Empty<CullingObject>();
    private static int[] _plainSlots = Array.Empty<int>();
    private static int _plainCount;

    private static FollowerCullingObject[] _followerObjects = Array.Empty<FollowerCullingObject>();
    private static int[] _followerSlots = Array.Empty<int>();
    private static int _followerCount;

    // 20-bucket schedules for CullingLightObject (+ Inverse) and CullingAdvancedLightObject.
    private static readonly CullingLightObject[][] LightBuckets = new CullingLightObject[LightBucketCount][];
    private static readonly int[][] LightBucketSlots = new int[LightBucketCount][];
    private static readonly int[] LightBucketCounts = new int[LightBucketCount];

    private static readonly CullingAdvancedLightObject[][] AdvLightBuckets = new CullingAdvancedLightObject[LightBucketCount][];
    private static readonly int[][] AdvLightBucketSlots = new int[LightBucketCount][];
    private static readonly int[] AdvLightBucketCounts = new int[LightBucketCount];

    // Double-buffered dirty-slot queue written atomically by CullingJob worker threads (and SetAutocullVisibility)
    // and swapped on the main thread after FinishCullingJob() completes.
    private static volatile int[] _dirtySlotsWrite = new int[DirtyBufferCapacity];
    private static int[] _dirtySlotsRead = new int[DirtyBufferCapacity];
    private static int _dirtyCount;
    private static int _dirtyOverflow;
    private static int _sawFallbackJob;
    private static volatile bool _fullVisScanNeeded = true;
    private static int _reconcileCursor;

    // Preserves each light's assigned bucket across snapshot rebuilds so unrelated registrations never drift its phase,
    // and maps slot index -> known CullingObject for O(1) dirty-list dispatch without type checks.
    private static sbyte[] _slotBucket = Array.Empty<sbyte>();
    private static CullingObject?[] _slotBucketOwner = Array.Empty<CullingObject?>();
    private static CullingObject?[] _slotKnownObject = Array.Empty<CullingObject?>();
    private static int _bucketTick;

    // Single-camera stationary skip state (main thread only; _lastJobValid may be cleared on worker exception).
    private static Camera? _lastCam;
    private static Vector3 _lastCamPos;
    private static Quaternion _lastCamRot;
    private static float _lastFov;
    private static float _lastNear;
    private static float _lastFar;
    private static float _lastAspect;

    private static int _objectErrorLogs;
    private static int _suppressedObjectErrors;
    private static float _lastObjectErrorLogAt = -1000f;

    static CullingManagerOpt()
    {
        for (int b = 0; b < LightBucketCount; b++)
        {
            LightBuckets[b] = Array.Empty<CullingLightObject>();
            LightBucketSlots[b] = Array.Empty<int>();
            AdvLightBuckets[b] = Array.Empty<CullingAdvancedLightObject>();
            AdvLightBucketSlots[b] = Array.Empty<int>();
        }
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
    private static bool RefreshMainGate()
    {
        bool on = RuntimeGate.InRaid
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.OptimizeCullingManager);
        _gateEnabled = on;
        return on;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;

        try
        {
            // Validate every reflected field before installing any Harmony patch.
            RuntimeHelpers.RunClassConstructor(typeof(Fields).TypeHandle);

            MethodInfo? mUpdate = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.Update), Type.EmptyTypes);
            MethodInfo? mSchedule = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.ScheduleCullingJobs), Type.EmptyTypes);
            MethodInfo? mExecute = AccessTools.Method(
                typeof(CullingManager.CullingJob),
                nameof(CullingManager.CullingJob.Execute),
                new[] { typeof(CullingManager.CullingJobParameters) });
            MethodInfo? mRegister = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.Register), new[] { typeof(ICullable) });
            MethodInfo? mUnregister = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.Unregister), new[] { typeof(ICullable) });
            MethodInfo? mUpdateSphere = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.UpdateSphere), new[] { typeof(ICullable), typeof(int) });
            MethodInfo? mUpdateSettings = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.UpdateCullingSettings), new[] { typeof(ICullable), typeof(int) });
            MethodInfo? mClearAll = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.ClearAllData), Type.EmptyTypes);
            MethodInfo? mClearCam = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.ClearCamData), Type.EmptyTypes);
            MethodInfo? mAddCam = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.AddCameraForCullingJob), new[] { typeof(Camera) });
            MethodInfo? mForceEnable = AccessTools.Method(typeof(CullingManager), nameof(CullingManager.ForceEnable), new[] { typeof(bool) });
            MethodInfo? mSetAutocull = AccessTools.Method(typeof(CullingObject), nameof(CullingObject.SetAutocullVisibility), new[] { typeof(bool) });

            if (mUpdate == null || mSchedule == null || mExecute == null || mRegister == null
                || mUnregister == null || mUpdateSphere == null || mUpdateSettings == null
                || mClearAll == null || mClearCam == null || mAddCam == null
                || mForceEnable == null || mSetAutocull == null)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeCullingManager, "CullingManager target method missing");
                _initialized = true;
                return;
            }

            harmony.Patch(mUpdate, prefix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(UpdatePrefix)));
            harmony.Patch(mSchedule, prefix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(ScheduleCullingJobsPrefix)));
            harmony.Patch(mExecute, prefix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(CullingJobExecutePrefix)));
            harmony.Patch(mRegister, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(RegisterPostfix)));
            harmony.Patch(mUnregister, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(UnregisterPostfix)));
            harmony.Patch(mUpdateSphere, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(UpdateSpherePostfix)));
            harmony.Patch(mUpdateSettings, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(UpdateCullingSettingsPostfix)));
            harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(ClearAllDataPostfix)));
            harmony.Patch(mClearCam, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(ClearCamDataPostfix)));
            harmony.Patch(mAddCam, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(AddCameraForCullingJobPostfix)));
            harmony.Patch(mForceEnable, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(ForceEnablePostfix)));
            harmony.Patch(mSetAutocull, postfix: new HarmonyMethod(typeof(CullingManagerOpt), nameof(SetAutocullVisibilityPostfix)));

            RefreshMainGate();
            _initialized = true;
        }
        catch (Exception ex)
        {
            RuntimeGate.MarkUnavailable(Settings.OptimizeCullingManager, ex.Message);
            _initialized = true;
        }
    }

    public static void Apply()
    {
        if (!RefreshMainGate() && _wasActive)
        {
            Reset();
        }
    }

    public static void OnRaidEnd()
    {
        Reset();
    }

    public static void Shutdown()
    {
        _gateEnabled = false;
        if (IsUnityAlive(_boundManager))
        {
            try
            {
                _boundManager!.FinishCullingJob();
            }
            catch
            {
                // Best-effort worker drain on teardown before clearing cached references.
            }
        }
        Reset();
        _initialized = false;
    }

    /// <summary>
    /// Clears all cached state and Unity object references (called on toggle off, ClearAllData, raid end,
    /// Shutdown, or error). Drops _jobSnapshot without mutating its arrays so any in-flight worker job finishes safely.
    /// </summary>
    public static void Reset()
    {
        _wasActive = false;
        _boundManager = null;
        _jobSnapshot = null;
        _lastCam = null;
        _lastJobValid = false;
        _activeDirty = true;
        _activeCount = 0;
        _bucketTick = 0;
        _fullVisScanNeeded = true;
        _reconcileCursor = 0;
        Volatile.Write(ref _dirtyCount, 0);
        Volatile.Write(ref _dirtyOverflow, 0);
        Volatile.Write(ref _sawFallbackJob, 0);
        Interlocked.Increment(ref _generation);

        _objectErrorLogs = 0;
        _suppressedObjectErrors = 0;
        _lastObjectErrorLogAt = -1000f;

        if (_knownObjects.Length > 0) Array.Clear(_knownObjects, 0, _knownObjects.Length);
        _knownCount = 0;

        _otherCount = 0;

        if (_plainObjects.Length > 0) Array.Clear(_plainObjects, 0, _plainObjects.Length);
        _plainCount = 0;

        if (_followerObjects.Length > 0) Array.Clear(_followerObjects, 0, _followerObjects.Length);
        _followerCount = 0;

        for (int b = 0; b < LightBucketCount; b++)
        {
            if (LightBuckets[b].Length > 0) Array.Clear(LightBuckets[b], 0, LightBuckets[b].Length);
            LightBucketCounts[b] = 0;

            if (AdvLightBuckets[b].Length > 0) Array.Clear(AdvLightBuckets[b], 0, AdvLightBuckets[b].Length);
            AdvLightBucketCounts[b] = 0;
        }

        if (_slotBucket.Length > 0)
        {
            for (int i = 0; i < _slotBucket.Length; i++) _slotBucket[i] = -1;
            Array.Clear(_slotBucketOwner, 0, _slotBucketOwner.Length);
            Array.Clear(_slotKnownObject, 0, _slotKnownObject.Length);
        }
    }

    // Pure bucket phase math: returns the bucket in [0, bucketCount) that matches vanilla's
    // `_currentUpdateIndex = (_currentUpdateIndex + 1) % bucketCount; if (_currentUpdateIndex == _updateIndex)`.
    public static int ComputeInitialBucket(int currentTick, int updateIndex, int currentUpdateIndex, int bucketCount)
    {
        int u = ((updateIndex % bucketCount) + bucketCount) % bucketCount;
        int c = ((currentUpdateIndex % bucketCount) + bucketCount) % bucketCount;
        int delay = (u - c + bucketCount - 1) % bucketCount;
        if (delay < 0) delay += bucketCount;
        int tick = ((currentTick % bucketCount) + bucketCount) % bucketCount;
        return (tick + delay) % bucketCount;
    }

    // Pure NaN-safe camera stationarity predicate (handles antipodal quaternion q == -q).
    // Caller must not overwrite the cached camera pose when this returns true so slow sub-epsilon drift still accumulates.
    public static bool IsCameraStationary(
        Vector3 pos, Vector3 lastPos,
        Quaternion rot, Quaternion lastRot,
        float fov, float lastFov,
        float near, float lastNear,
        float far, float lastFar,
        float aspect, float lastAspect)
    {
        float dx = pos.x - lastPos.x;
        float dy = pos.y - lastPos.y;
        float dz = pos.z - lastPos.z;
        if (!(dx * dx + dy * dy + dz * dz < PositionEpsilonSqr)) return false;

        float dot = rot.x * lastRot.x + rot.y * lastRot.y + rot.z * lastRot.z + rot.w * lastRot.w;
        if (!(Math.Abs(dot) >= RotationDotThreshold)) return false;

        if (!(Math.Abs(fov - lastFov) <= ProjectionEpsilon)) return false;
        if (!(Math.Abs(near - lastNear) <= ProjectionEpsilon)) return false;
        if (!(Math.Abs(far - lastFar) <= ProjectionEpsilon)) return false;
        if (!(Math.Abs(aspect - lastAspect) <= ProjectionEpsilon)) return false;
        return true;
    }

    private static SlotKind Classify(ICullable cullable)
    {
        Type type = cullable.GetType();
        if (type == typeof(CullingLightObject) || type == typeof(CullingLightObjectInverse)) return SlotKind.Light;
        if (type == typeof(CullingAdvancedLightObject)) return SlotKind.AdvancedLight;
        if (type == typeof(CullingObject)) return SlotKind.PlainObject;
        if (type == typeof(FollowerCullingObject)) return SlotKind.Follower;
        return SlotKind.Other;
    }

    private static void BindManager(CullingManager manager)
    {
        Reset();
        _boundManager = manager;
    }

    private static void EnsureSlotMetadataCapacity(int slotCapacity)
    {
        if (_slotBucket.Length >= slotCapacity) return;
        int prevLen = _slotBucket.Length;
        Array.Resize(ref _slotBucket, slotCapacity);
        Array.Resize(ref _slotBucketOwner, slotCapacity);
        Array.Resize(ref _slotKnownObject, slotCapacity);
        for (int i = prevLen; i < slotCapacity; i++) _slotBucket[i] = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushDirty(int slot, int[] dirtySlots)
    {
        int pos = Interlocked.Increment(ref _dirtyCount) - 1;
        if ((uint)pos < (uint)dirtySlots.Length)
        {
            dirtySlots[pos] = slot;
        }
        else
        {
            Interlocked.Exchange(ref _dirtyOverflow, 1);
        }
    }

    private static void PushDirtyFromMain(int slot)
    {
        if (slot < 0) return;
        PushDirty(slot, _dirtySlotsWrite);
    }

    private static void EnsureKnownCapacity(int needed)
    {
        if (_knownIndices.Length >= needed) return;
        int cap = Math.Max(64, Math.Max(needed, _knownIndices.Length * 2));
        Array.Resize(ref _knownIndices, cap);
        Array.Resize(ref _knownObjects, cap);
    }

    private static void EnsureOtherCapacity(int needed)
    {
        if (_otherIndices.Length >= needed) return;
        int cap = Math.Max(16, Math.Max(needed, _otherIndices.Length * 2));
        Array.Resize(ref _otherIndices, cap);
    }

    private static void EnsurePlainCapacity(int needed)
    {
        if (_plainObjects.Length >= needed) return;
        int cap = Math.Max(32, Math.Max(needed, _plainObjects.Length * 2));
        Array.Resize(ref _plainObjects, cap);
        Array.Resize(ref _plainSlots, cap);
    }

    private static void EnsureFollowerCapacity(int needed)
    {
        if (_followerObjects.Length >= needed) return;
        int cap = Math.Max(16, Math.Max(needed, _followerObjects.Length * 2));
        Array.Resize(ref _followerObjects, cap);
        Array.Resize(ref _followerSlots, cap);
    }

    private static void AppendLightBucket(int bucket, int slot, CullingLightObject light)
    {
        int count = LightBucketCounts[bucket];
        CullingLightObject[] arr = LightBuckets[bucket];
        if (count >= arr.Length)
        {
            int cap = Math.Max(32, arr.Length * 2);
            Array.Resize(ref LightBuckets[bucket], cap);
            Array.Resize(ref LightBucketSlots[bucket], cap);
            arr = LightBuckets[bucket];
        }

        arr[count] = light;
        LightBucketSlots[bucket][count] = slot;
        LightBucketCounts[bucket] = count + 1;
    }

    private static void AppendAdvLightBucket(int bucket, int slot, CullingAdvancedLightObject light)
    {
        int count = AdvLightBucketCounts[bucket];
        CullingAdvancedLightObject[] arr = AdvLightBuckets[bucket];
        if (count >= arr.Length)
        {
            int cap = Math.Max(16, arr.Length * 2);
            Array.Resize(ref AdvLightBuckets[bucket], cap);
            Array.Resize(ref AdvLightBucketSlots[bucket], cap);
            arr = AdvLightBuckets[bucket];
        }

        arr[count] = light;
        AdvLightBucketSlots[bucket][count] = slot;
        AdvLightBucketCounts[bucket] = count + 1;
    }

    // Main thread only, called when no CullingJob is in flight (between FinishCullingJob and ScheduleCullingJobs).
    private static void SyncSnapshot(
        CullingManager manager,
        CullingManager.CullingObjectData[] objectsData,
        BoundingSphere[] spheres,
        List<int> activeList)
    {
        int rawCount = activeList.Count;
        EnsureSlotMetadataCapacity(objectsData.Length);
        if (_slotKnownObject.Length > 0) Array.Clear(_slotKnownObject, 0, _slotKnownObject.Length);

        int prevKnown = _knownCount;
        int prevPlain = _plainCount;
        int prevFollower = _followerCount;

        _knownCount = 0;
        _otherCount = 0;
        _plainCount = 0;
        _followerCount = 0;

        Span<int> prevLightCounts = stackalloc int[LightBucketCount];
        Span<int> prevAdvCounts = stackalloc int[LightBucketCount];
        for (int b = 0; b < LightBucketCount; b++)
        {
            prevLightCounts[b] = LightBucketCounts[b];
            LightBucketCounts[b] = 0;
            prevAdvCounts[b] = AdvLightBucketCounts[b];
            AdvLightBucketCounts[b] = 0;
        }

        int[] jobIndices;
        CullingObject?[] jobObjects;
        int snapshotCount = 0;

        if (rawCount == 0)
        {
            jobIndices = Array.Empty<int>();
            jobObjects = Array.Empty<CullingObject?>();
        }
        else
        {
            jobIndices = new int[rawCount];
            jobObjects = new CullingObject?[rawCount];
            EnsureKnownCapacity(rawCount);

            for (int i = 0; i < rawCount; i++)
            {
                int num = activeList[i];
                if ((uint)num >= (uint)objectsData.Length || (uint)num >= (uint)spheres.Length) continue;
                ICullable? cullable = objectsData[num].CullingObject;
                if (cullable == null) continue;

                SlotKind kind = Classify(cullable);
                if (kind == SlotKind.Other)
                {
                    jobIndices[snapshotCount] = num;
                    jobObjects[snapshotCount] = null;
                    snapshotCount++;

                    EnsureOtherCapacity(_otherCount + 1);
                    _otherIndices[_otherCount++] = num;
                    continue;
                }

                var co = (CullingObject)cullable;
                jobIndices[snapshotCount] = num;
                jobObjects[snapshotCount] = co;
                snapshotCount++;

                _knownIndices[_knownCount] = num;
                _knownObjects[_knownCount] = co;
                _knownCount++;
                _slotKnownObject[num] = co;

                switch (kind)
                {
                    case SlotKind.Light:
                    {
                        var light = (CullingLightObject)co;
                        int bucket = _slotBucket[num];
                        if (bucket < 0 || bucket >= LightBucketCount || !ReferenceEquals(_slotBucketOwner[num], light))
                        {
                            bucket = ComputeInitialBucket(
                                _bucketTick,
                                Fields.LightUpdateIndex(light),
                                Fields.LightCurrentUpdateIndex(light),
                                LightBucketCount);
                            _slotBucket[num] = (sbyte)bucket;
                            _slotBucketOwner[num] = light;
                        }

                        AppendLightBucket(bucket, num, light);
                        break;
                    }
                    case SlotKind.AdvancedLight:
                    {
                        var advLight = (CullingAdvancedLightObject)co;
                        int bucket = _slotBucket[num];
                        if (bucket < 0 || bucket >= LightBucketCount || !ReferenceEquals(_slotBucketOwner[num], advLight))
                        {
                            bucket = ComputeInitialBucket(
                                _bucketTick,
                                Fields.AdvLightUpdateIndex(advLight),
                                Fields.AdvLightCurrentUpdateIndex(advLight),
                                LightBucketCount);
                            _slotBucket[num] = (sbyte)bucket;
                            _slotBucketOwner[num] = advLight;
                        }

                        AppendAdvLightBucket(bucket, num, advLight);
                        break;
                    }
                    case SlotKind.PlainObject:
                    {
                        EnsurePlainCapacity(_plainCount + 1);
                        _plainObjects[_plainCount] = co;
                        _plainSlots[_plainCount] = num;
                        _plainCount++;
                        break;
                    }
                    case SlotKind.Follower:
                    {
                        EnsureFollowerCapacity(_followerCount + 1);
                        _followerObjects[_followerCount] = (FollowerCullingObject)co;
                        _followerSlots[_followerCount] = num;
                        _followerCount++;
                        break;
                    }
                }
            }
        }

        // Release any stale tail object references so unregistered objects never stay rooted.
        if (_knownCount < prevKnown) Array.Clear(_knownObjects, _knownCount, prevKnown - _knownCount);
        if (_plainCount < prevPlain) Array.Clear(_plainObjects, _plainCount, prevPlain - _plainCount);
        if (_followerCount < prevFollower) Array.Clear(_followerObjects, _followerCount, prevFollower - _followerCount);

        for (int b = 0; b < LightBucketCount; b++)
        {
            if (LightBucketCounts[b] < prevLightCounts[b])
                Array.Clear(LightBuckets[b], LightBucketCounts[b], prevLightCounts[b] - LightBucketCounts[b]);
            if (AdvLightBucketCounts[b] < prevAdvCounts[b])
                Array.Clear(AdvLightBuckets[b], AdvLightBucketCounts[b], prevAdvCounts[b] - AdvLightBucketCounts[b]);
        }

        _jobSnapshot = new JobSnapshot(manager, objectsData, spheres, jobIndices, jobObjects, snapshotCount);
        _activeCount = rawCount;
        _activeDirty = false;
        _fullVisScanNeeded = true;
        _reconcileCursor = 0;
    }

    private static void LogObjectError(string stage, object? obj, Exception ex)
    {
        float now = Time.unscaledTime;
        if (_objectErrorLogs < MaxImmediateObjectErrorLogs || now - _lastObjectErrorLogAt >= ObjectErrorLogIntervalSeconds)
        {
            int suppressed = _suppressedObjectErrors;
            _suppressedObjectErrors = 0;
            _objectErrorLogs++;
            _lastObjectErrorLogAt = now;
            string name = obj is UnityEngine.Object uo && IsUnityAlive(uo)
                ? uo.name
                : obj?.GetType().Name ?? "null";
            string extra = suppressed > 0 ? $" (+{suppressed} suppressed)" : string.Empty;
            _log?.LogWarning($"[CullingManagerOpt] EFT {stage} threw on {name}{extra}: {ex.GetType().Name}: {ex.Message}");
        }
        else
        {
            _suppressedObjectErrors++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvokeVisibilitySafe(CullingObject co, bool want)
    {
        try
        {
            co.SetVisibility(want);
        }
        catch (Exception ex)
        {
            LogObjectError("SetVisibility", co, ex);
        }
    }

    private static void ReconcileKnownSlice(CullingManager.CullingObjectData[] objectsData, int knownCount)
    {
        int slice = (knownCount + ReconcileDivisor - 1) / ReconcileDivisor;
        int idx = _reconcileCursor;
        if ((uint)idx >= (uint)knownCount) idx = 0;

        int[] knownIndices = _knownIndices;
        CullingObject[] knownObjects = _knownObjects;
        int end = idx + slice;
        if (end <= knownCount)
        {
            for (int i = idx; i < end; i++)
            {
                int num = knownIndices[i];
                ref CullingManager.CullingObjectData data = ref objectsData[num];
                CullingObject? co = knownObjects[i];
                if (co is null || !ReferenceEquals(data.CullingObject, co)) continue;

                bool want = data.JobVisibilityFlag;
                if (co.IsVisible != want) InvokeVisibilitySafe(co, want);
                if (data.VisibilityData.InOpticFructum) data.VisibilityData.InOpticFructum = false;
            }

            _reconcileCursor = end == knownCount ? 0 : end;
        }
        else
        {
            for (int i = idx; i < knownCount; i++)
            {
                int num = knownIndices[i];
                ref CullingManager.CullingObjectData data = ref objectsData[num];
                CullingObject? co = knownObjects[i];
                if (co is null || !ReferenceEquals(data.CullingObject, co)) continue;

                bool want = data.JobVisibilityFlag;
                if (co.IsVisible != want) InvokeVisibilitySafe(co, want);
                if (data.VisibilityData.InOpticFructum) data.VisibilityData.InOpticFructum = false;
            }

            int rem = end - knownCount;
            for (int i = 0; i < rem; i++)
            {
                int num = knownIndices[i];
                ref CullingManager.CullingObjectData data = ref objectsData[num];
                CullingObject? co = knownObjects[i];
                if (co is null || !ReferenceEquals(data.CullingObject, co)) continue;

                bool want = data.JobVisibilityFlag;
                if (co.IsVisible != want) InvokeVisibilitySafe(co, want);
                if (data.VisibilityData.InOpticFructum) data.VisibilityData.InOpticFructum = false;
            }

            _reconcileCursor = rem;
        }
    }

    private static void UpdateOtherObjects(CullingManager.CullingObjectData[] objectsData)
    {
        int[] otherIndices = _otherIndices;
        int otherCount = _otherCount;
        int i = 0;
        while (i < otherCount)
        {
            try
            {
                for (; i < otherCount; i++)
                {
                    int num = otherIndices[i];
                    ref CullingManager.CullingObjectData data = ref objectsData[num];
                    ICullable? cullable = data.CullingObject;
                    if (cullable == null) continue;

                    data.VisibilityData.InOpticFructum = false;
                    cullable.SetVisibility(data.JobVisibilityFlag);
                    if (cullable.IsAutocullVisible) cullable.CustomUpdate();
                }
            }
            catch (Exception ex)
            {
                ICullable? failed = i < otherCount ? objectsData[otherIndices[i]].CullingObject : null;
                LogObjectError("ICullable.Update", failed, ex);
                i++;
            }
        }
    }

    private static void UpdatePlainObjects(
        CullingManager.CullingObjectData[] objectsData,
        CullingManager? mgrInstance,
        bool hasInstance)
    {
        CullingObject[] plainObjects = _plainObjects;
        int[] plainSlots = _plainSlots;
        int plainCount = _plainCount;
        int i = 0;
        while (i < plainCount)
        {
            try
            {
                for (; i < plainCount; i++)
                {
                    CullingObject? co = plainObjects[i];
                    int slot = plainSlots[i];
                    if (co is null || !ReferenceEquals(objectsData[slot].CullingObject, co) || !co.IsAutocullVisible) continue;

                    Transform? tr = co._transform;
                    if (IsUnityAlive(tr) && tr!.hasChanged)
                    {
                        Fields.SafeMultithreadedPosition(co) = tr.position;
                        if (hasInstance) mgrInstance!.UpdateSphere(co);
                        tr.hasChanged = false;
                    }
                }
            }
            catch (Exception ex)
            {
                LogObjectError("CullingObject.CustomUpdate", i < plainCount ? plainObjects[i] : null, ex);
                i++;
            }
        }
    }

    private static void UpdateFollowers(CullingManager.CullingObjectData[] objectsData)
    {
        FollowerCullingObject[] followerObjects = _followerObjects;
        int[] followerSlots = _followerSlots;
        int followerCount = _followerCount;
        int i = 0;
        while (i < followerCount)
        {
            try
            {
                for (; i < followerCount; i++)
                {
                    FollowerCullingObject? follower = followerObjects[i];
                    int slot = followerSlots[i];
                    if (follower is null || !ReferenceEquals(objectsData[slot].CullingObject, follower) || !follower.IsAutocullVisible) continue;

                    follower.CustomUpdate();
                }
            }
            catch (Exception ex)
            {
                LogObjectError("FollowerCullingObject.CustomUpdate", i < followerCount ? followerObjects[i] : null, ex);
                i++;
            }
        }
    }

    private static void UpdateLightBucket(
        CullingManager.CullingObjectData[] objectsData,
        CullingManager mgrInstance,
        int bucket)
    {
        CullingLightObject[] lights = LightBuckets[bucket];
        int[] lightSlots = LightBucketSlots[bucket];
        int lightCount = LightBucketCounts[bucket];
        int i = 0;
        while (i < lightCount)
        {
            try
            {
                for (; i < lightCount; i++)
                {
                    CullingLightObject? light = lights[i];
                    int slot = lightSlots[i];
                    if (light is null || !ReferenceEquals(objectsData[slot].CullingObject, light) || !light.IsAutocullVisible) continue;

                    Fields.LightCurrentUpdateIndex(light) = Fields.LightUpdateIndex(light);
                    Transform? tr = light._transform;
                    if (IsUnityAlive(tr) && tr!.hasChanged)
                    {
                        Fields.SafeMultithreadedPosition(light) = tr.position;
                        mgrInstance.UpdateSphere(light);
                        tr.hasChanged = false;
                    }

                    light.UpdateIntensity();
                }
            }
            catch (Exception ex)
            {
                LogObjectError("CullingLightObject.UpdateIntensity", i < lightCount ? lights[i] : null, ex);
                i++;
            }
        }
    }

    private static void UpdateAdvLightBucket(
        CullingManager.CullingObjectData[] objectsData,
        CullingManager? mgrInstance,
        bool hasInstance,
        int bucket)
    {
        CullingAdvancedLightObject[] advLights = AdvLightBuckets[bucket];
        int[] advSlots = AdvLightBucketSlots[bucket];
        int advCount = AdvLightBucketCounts[bucket];
        int i = 0;
        while (i < advCount)
        {
            try
            {
                for (; i < advCount; i++)
                {
                    CullingAdvancedLightObject? advLight = advLights[i];
                    int slot = advSlots[i];
                    if (advLight is null || !ReferenceEquals(objectsData[slot].CullingObject, advLight) || !advLight.IsAutocullVisible) continue;

                    Fields.AdvLightCurrentUpdateIndex(advLight) = Fields.AdvLightUpdateIndex(advLight);
                    Transform? tr = advLight._transform;
                    if (IsUnityAlive(tr) && tr!.hasChanged)
                    {
                        Fields.SafeMultithreadedPosition(advLight) = tr.position;
                        if (hasInstance) mgrInstance!.UpdateSphere(advLight);
                        tr.hasChanged = false;
                    }

                    if (hasInstance) advLight.UpdateIntensity();
                }
            }
            catch (Exception ex)
            {
                LogObjectError("CullingAdvancedLightObject.UpdateIntensity", i < advCount ? advLights[i] : null, ex);
                i++;
            }
        }
    }

    private static bool UpdatePrefix(CullingManager __instance)
    {
        if (!RefreshMainGate())
        {
            if (_wasActive) Reset();
            return true;
        }

        bool enteredWork = false;
        bool scheduledJobs = false;
        try
        {
            __instance.FinishCullingJob();

            CullingManager.CullingObjectData[]? objectsData = Fields.ObjectsData(__instance);
            BoundingSphere[]? spheres = Fields.Spheres(__instance);
            List<int>? activeList = Fields.ActiveSpheresIndices(__instance);
            if (objectsData == null || spheres == null || activeList == null)
            {
                __instance.ScheduleCullingJobs();
                return false;
            }

            if (!ReferenceEquals(_boundManager, __instance)) BindManager(__instance);
            _wasActive = true;
            if (_activeDirty || _activeCount != activeList.Count) SyncSnapshot(__instance, objectsData, spheres, activeList);

            enteredWork = true;

            // 1. Lossless dirty-list visibility transitions + InOpticFructum clear for known CullingObject types.
            // FinishCullingJob() has already completed above, so no worker threads are writing _dirtySlotsWrite.
            int[] readBuf = _dirtySlotsWrite;
            int dirtyCount = Volatile.Read(ref _dirtyCount);
            bool dirtyOverflow = Volatile.Read(ref _dirtyOverflow) != 0;
            bool sawFallback = Volatile.Read(ref _sawFallbackJob) != 0;
            _dirtySlotsWrite = _dirtySlotsRead;
            _dirtySlotsRead = readBuf;
            Volatile.Write(ref _dirtyCount, 0);
            Volatile.Write(ref _dirtyOverflow, 0);
            Volatile.Write(ref _sawFallbackJob, 0);

            bool needFull = _fullVisScanNeeded || dirtyOverflow || sawFallback;
            _fullVisScanNeeded = false;

            int knownCount = _knownCount;
            if (needFull)
            {
                int[] knownIndices = _knownIndices;
                CullingObject[] knownObjects = _knownObjects;
                for (int i = 0; i < knownCount; i++)
                {
                    int num = knownIndices[i];
                    ref CullingManager.CullingObjectData data = ref objectsData[num];
                    CullingObject? co = knownObjects[i];
                    if (co is null || !ReferenceEquals(data.CullingObject, co)) continue;

                    bool want = data.JobVisibilityFlag;
                    if (co.IsVisible != want) InvokeVisibilitySafe(co, want);
                    if (data.VisibilityData.InOpticFructum) data.VisibilityData.InOpticFructum = false;
                }

                _reconcileCursor = 0;
            }
            else
            {
                if (dirtyCount > 0)
                {
                    int limit = dirtyCount < readBuf.Length ? dirtyCount : readBuf.Length;
                    CullingObject?[] slotKnown = _slotKnownObject;
                    uint slotKnownLen = (uint)slotKnown.Length;
                    uint dataLen = (uint)objectsData.Length;
                    for (int i = 0; i < limit; i++)
                    {
                        int num = readBuf[i];
                        if ((uint)num >= dataLen || (uint)num >= slotKnownLen) continue;
                        CullingObject? co = slotKnown[num];
                        if (co is null) continue;
                        ref CullingManager.CullingObjectData data = ref objectsData[num];
                        if (!ReferenceEquals(data.CullingObject, co)) continue;

                        bool want = data.JobVisibilityFlag;
                        if (co.IsVisible != want) InvokeVisibilitySafe(co, want);
                        if (data.VisibilityData.InOpticFructum) data.VisibilityData.InOpticFructum = false;
                    }
                }

                // Defense-in-depth 1/64 rotating reconciliation slice catches any third-party mod mutating
                // CullingObject.IsVisible directly while the camera is stationary.
                if (knownCount > 0) ReconcileKnownSlice(objectsData, knownCount);
            }

            // 2. Full vanilla path for any unknown ICullable or third-party CullingObject subclass (0 in vanilla EFT).
            if (_otherCount > 0) UpdateOtherObjects(objectsData);

            // Single alive check per frame (replaces thousands of native `(bool)CullingManager.Instance` calls).
            CullingManager? mgrInstance = CullingManager.Instance;
            bool hasInstance = IsUnityAlive(mgrInstance);

            // 3. Every-frame CustomUpdate for non-light CullingObject and FollowerCullingObject.
            if (_plainCount > 0) UpdatePlainObjects(objectsData, mgrInstance, hasInstance);
            if (_followerCount > 0) UpdateFollowers(objectsData);

            // 4. 20-bucket CustomUpdate for CullingLightObject (+ Inverse) and CullingAdvancedLightObject.
            int bucket = _bucketTick;
            _bucketTick = (bucket + 1) % LightBucketCount;

            if (hasInstance && LightBucketCounts[bucket] > 0) UpdateLightBucket(objectsData, mgrInstance!, bucket);
            if (AdvLightBucketCounts[bucket] > 0) UpdateAdvLightBucket(objectsData, mgrInstance, hasInstance, bucket);

            __instance.ScheduleCullingJobs();
            scheduledJobs = true;
            return false;
        }
        catch (Exception ex)
        {
            Reset();
            _gateEnabled = false;
            RuntimeGate.Fail(Settings.OptimizeCullingManager, ex, "CullingManager.Update");
            if (!enteredWork) return true;
            if (!scheduledJobs)
            {
                try
                {
                    __instance.ScheduleCullingJobs();
                }
                catch
                {
                    // Best-effort job scheduling; vanilla Update takes over on the next frame.
                }
            }

            return false;
        }
    }

    private static bool ScheduleCullingJobsPrefix(CullingManager __instance)
    {
        if (!RefreshMainGate())
        {
            _lastJobValid = false;
            _jobSnapshot = null;
            return true;
        }

        try
        {
            Dictionary<int, CullingManager.CullingJobParameters>? jobParams = CullingManager.CullingJob.JobParameters;
            if (jobParams == null || jobParams.Count == 0)
            {
                _lastJobValid = false;
                return false;
            }

            CullingManager.CullingObjectData[]? objectsData = Fields.ObjectsData(__instance);
            BoundingSphere[]? spheres = Fields.Spheres(__instance);
            List<int>? activeList = Fields.ActiveSpheresIndices(__instance);
            List<JobHandle>? cullingJobs = Fields.CullingJobs(__instance);
            if (objectsData == null || spheres == null || activeList == null || cullingJobs == null)
            {
                _lastJobValid = false;
                _fullVisScanNeeded = true;
                return true;
            }

            if (!ReferenceEquals(_boundManager, __instance)) BindManager(__instance);
            _wasActive = true;
            if (_activeDirty || _activeCount != activeList.Count || _jobSnapshot == null)
                SyncSnapshot(__instance, objectsData, spheres, activeList);

            // Multi-camera mode (e.g. FPS + optic/debug): never skip because InOpticFructum OR-combines across jobs.
            if (jobParams.Count != 1)
            {
                _lastJobValid = false;
                return true;
            }

            CullingManager.CullingJobParameters? single = null;
            foreach (KeyValuePair<int, CullingManager.CullingJobParameters> kv in jobParams)
            {
                single = kv.Value;
                break;
            }

            if (single == null || single.CameraFrustrum == null)
            {
                _lastJobValid = false;
                _fullVisScanNeeded = true;
                return true;
            }

            Camera? cam = single.CameraInstance;
            if (!IsUnityAlive(cam))
            {
                _lastJobValid = false;
                return false;
            }

            bool camEnabled = cam!.enabled;
            Transform camTransform = cam.transform;
            Vector3 pos = camTransform.position;
            Quaternion rot = camTransform.rotation;
            float fov = cam.fieldOfView * single.FovMultiplicator;
            float near = cam.nearClipPlane;
            float far = cam.farClipPlane;
            float aspect = cam.aspect;
            bool isOptic = CameraManager.Exist && CameraManager.Instance?.OpticCameraManager?.Camera == cam;

            if (!camEnabled)
            {
                single.CameraPosition = pos;
                single.IsCameraEnabled = false;
                single.IsOpticCamera = isOptic;
                _lastJobValid = false;
                return false;
            }

            int gen = Volatile.Read(ref _generation);
            if (_lastJobValid &&
                !isOptic &&
                _otherCount == 0 &&
                gen == _lastJobGeneration &&
                ReferenceEquals(cam, _lastCam) &&
                IsCameraStationary(pos, _lastCamPos, rot, _lastCamRot, fov, _lastFov, near, _lastNear, far, _lastFar, aspect, _lastAspect))
            {
                single.IsCameraEnabled = true;
                single.IsOpticCamera = false;
                return false;
            }

            single.CameraPosition = pos;
            single.IsCameraEnabled = true;
            single.IsOpticCamera = isOptic;
            single.CameraFrustrum.Update(pos, rot, fov, near, far, aspect);

            _lastCam = cam;
            _lastCamPos = pos;
            _lastCamRot = rot;
            _lastFov = fov;
            _lastNear = near;
            _lastFar = far;
            _lastAspect = aspect;
            _lastJobGeneration = gen;
            _lastJobValid = !isOptic && _otherCount == 0;

            var jobData = new CullingManager.CullingJob { JobId = cam.GetInstanceID() };
            cullingJobs.Add(jobData.Schedule());
            JobHandle.ScheduleBatchedJobs();
            return false;
        }
        catch (Exception ex)
        {
            Reset();
            _gateEnabled = false;
            RuntimeGate.Fail(Settings.OptimizeCullingManager, ex, "CullingManager.ScheduleCullingJobs");
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ProcessUnknownJobSlot(
        ref CullingManager.CullingObjectData data,
        ref BoundingSphere sphere,
        BoundingFrustum frustum,
        float camX,
        float camY,
        float camZ,
        bool isOptic)
    {
        ICullable? cullable = data.CullingObject;
        if (cullable == null) return;

        Vector3 pos = cullable.SafeMultithreadedPosition;
        float dx = camX - pos.x;
        float dy = camY - pos.y;
        float dz = camZ - pos.z;
        float sqrMag = dx * dx + dy * dy + dz * dz;

        data.VisibilityData.CurrentCameraDistanceSqr = sqrMag;
        cullable.SqrCameraDistance = sqrMag;
        bool culledByDist = sqrMag > data.CullingDistanceSqr;
        data.VisibilityData.IsCulledByDistance = culledByDist;

        bool visible;
        if (data.VisibilityData.CullingByDistanceOnly)
        {
            visible = !culledByDist;
        }
        else if (!culledByDist || isOptic)
        {
            bool inFrustum = frustum.IntersectsSphere(ref sphere);
            if (isOptic && inFrustum) data.VisibilityData.InOpticFructum = true;
            data.VisibilityData.InFpsFrustum = inFrustum;
            visible = (!culledByDist && inFrustum) || data.VisibilityData.InOpticFructum;
        }
        else
        {
            data.VisibilityData.InFpsFrustum = false;
            visible = data.VisibilityData.InOpticFructum;
        }

        data.JobVisibilityFlag = visible && cullable.IsAutocullVisible;
    }

    private static bool CullingJobExecutePrefix(CullingManager.CullingJobParameters parameters)
    {
        if (!_gateEnabled)
        {
            Interlocked.Exchange(ref _sawFallbackJob, 1);
            return true;
        }

        JobSnapshot? snap = _jobSnapshot;
        if (snap == null || parameters == null)
        {
            Interlocked.Exchange(ref _sawFallbackJob, 1);
            return true;
        }

        try
        {
            CullingManager? mgr = CullingManager.Instance;
            if (!IsUnityAlive(mgr) || !parameters.IsCameraEnabled)
                return false;
            if (!ReferenceEquals(snap.Manager, mgr))
            {
                Interlocked.Exchange(ref _sawFallbackJob, 1);
                return true;
            }

            BoundingFrustum? frustum = parameters.CameraFrustrum;
            if (frustum == null || frustum._planeNormal == null || frustum._planeDistance == null ||
                frustum._planeNormal.Length < 6 || frustum._planeDistance.Length < 6)
            {
                Interlocked.Exchange(ref _sawFallbackJob, 1);
                return true;
            }

            // Hoist all 6 frustum planes and camera coordinates into locals once per job.
            Vector3[] normals = frustum._planeNormal;
            float[] distances = frustum._planeDistance;
            Vector3 n0 = normals[0]; float d0 = distances[0];
            Vector3 n1 = normals[1]; float d1 = distances[1];
            Vector3 n2 = normals[2]; float d2 = distances[2];
            Vector3 n3 = normals[3]; float d3 = distances[3];
            Vector3 n4 = normals[4]; float d4 = distances[4];
            Vector3 n5 = normals[5]; float d5 = distances[5];
            float n0x = n0.x, n0y = n0.y, n0z = n0.z;
            float n1x = n1.x, n1y = n1.y, n1z = n1.z;
            float n2x = n2.x, n2y = n2.y, n2z = n2.z;
            float n3x = n3.x, n3y = n3.y, n3z = n3.z;
            float n4x = n4.x, n4y = n4.y, n4z = n4.z;
            float n5x = n5.x, n5y = n5.y, n5z = n5.z;

            Vector3 camPos = parameters.CameraPosition;
            float camX = camPos.x, camY = camPos.y, camZ = camPos.z;
            bool isOptic = parameters.IsOpticCamera;

            CullingManager.CullingObjectData[] objectsData = snap.ObjectsData;
            BoundingSphere[] spheres = snap.Spheres;
            int[] indices = snap.Indices;
            CullingObject?[] jobObjects = snap.Objects;
            int count = snap.Count;
            uint dataLen = (uint)Math.Min(objectsData.Length, spheres.Length);
            int[] dirtySlots = _dirtySlotsWrite;

            for (int i = 0; i < count; i++)
            {
                int num = indices[i];
                if ((uint)num >= dataLen) continue;
                ref CullingManager.CullingObjectData data = ref objectsData[num];
                CullingObject? co = jobObjects[i];

                if (co is null)
                {
                    ProcessUnknownJobSlot(ref data, ref spheres[num], frustum, camX, camY, camZ, isOptic);
                    continue;
                }

                if (!ReferenceEquals(data.CullingObject, co)) continue;

                Vector3 pos = co.SafeMultithreadedPosition;
                float dx = camX - pos.x;
                float dy = camY - pos.y;
                float dz = camZ - pos.z;
                float sqrMag = dx * dx + dy * dy + dz * dz;

                data.VisibilityData.CurrentCameraDistanceSqr = sqrMag;
                co.SqrCameraDistance = sqrMag;
                bool culledByDist = sqrMag > data.CullingDistanceSqr;
                data.VisibilityData.IsCulledByDistance = culledByDist;

                bool visible;
                bool wroteOptic = false;
                if (data.VisibilityData.CullingByDistanceOnly)
                {
                    visible = !culledByDist;
                }
                else if (!culledByDist || isOptic)
                {
                    ref BoundingSphere sp = ref spheres[num];
                    float sx = sp.position.x, sy = sp.position.y, sz = sp.position.z;
                    float negR = -sp.radius;
                    bool inFrustum =
                        n0x * sx + n0y * sy + n0z * sz + d0 >= negR &&
                        n1x * sx + n1y * sy + n1z * sz + d1 >= negR &&
                        n2x * sx + n2y * sy + n2z * sz + d2 >= negR &&
                        n3x * sx + n3y * sy + n3z * sz + d3 >= negR &&
                        n4x * sx + n4y * sy + n4z * sz + d4 >= negR &&
                        n5x * sx + n5y * sy + n5z * sz + d5 >= negR;
                    if (isOptic && inFrustum)
                    {
                        data.VisibilityData.InOpticFructum = true;
                        wroteOptic = true;
                    }
                    data.VisibilityData.InFpsFrustum = inFrustum;
                    visible = (!culledByDist && inFrustum) || data.VisibilityData.InOpticFructum;
                }
                else
                {
                    data.VisibilityData.InFpsFrustum = false;
                    visible = data.VisibilityData.InOpticFructum;
                }

                bool want = visible && co.IsAutocullVisible;
                data.JobVisibilityFlag = want;
                if (wroteOptic || co.IsVisible != want)
                {
                    PushDirty(num, dirtySlots);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            // Worker-safe failure handoff: immediately disable volatile gate and report error.
            // Next main-thread UpdatePrefix / Apply() sees the gate off and calls Reset() cleanly.
            _lastJobValid = false;
            _gateEnabled = false;
            RuntimeGate.Fail(Settings.OptimizeCullingManager, ex, "CullingJob.Execute");
            return false;
        }
    }

    private static void RegisterPostfix()
    {
        _activeDirty = true;
        _fullVisScanNeeded = true;
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);
    }

    private static void UnregisterPostfix(ICullable o)
    {
        _activeDirty = true;
        _fullVisScanNeeded = true;
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);

        if (o is not null)
        {
            int idx = o.Index;
            if ((uint)idx < (uint)_slotBucket.Length)
            {
                _slotBucket[idx] = -1;
                _slotBucketOwner[idx] = null;
                _slotKnownObject[idx] = null;
            }
        }
    }

    private static void UpdateSpherePostfix()
    {
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);
    }

    private static void UpdateCullingSettingsPostfix()
    {
        _activeDirty = true;
        _fullVisScanNeeded = true;
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);
    }

    private static void ClearAllDataPostfix()
    {
        Reset();
    }

    private static void ClearCamDataPostfix()
    {
        _lastJobValid = false;
        _fullVisScanNeeded = true;
        _lastCam = null;
        Interlocked.Increment(ref _generation);
    }

    private static void AddCameraForCullingJobPostfix()
    {
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);
    }

    private static void ForceEnablePostfix()
    {
        _lastJobValid = false;
        _fullVisScanNeeded = true;
        Interlocked.Increment(ref _generation);
    }

    private static void SetAutocullVisibilityPostfix(CullingObject __instance)
    {
        _lastJobValid = false;
        Interlocked.Increment(ref _generation);
        if (_wasActive && __instance is not null) PushDirtyFromMain(__instance.Index);
    }
}
