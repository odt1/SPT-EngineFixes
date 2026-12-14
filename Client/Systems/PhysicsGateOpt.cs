using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Airdrop;
using EFT.Interactive;
using EFT.SynchronizableObjects;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Stops three vanilla leaks that keep PhysicsExtensions.Simulation (Physics.Simulate every frame) running, plus one
/// related transform-sync bug:
/// 1. BTR suspension: unregisters the suspension body from PhysicsExtensions.UpdateController._rigidbodies when the BTR
///    parks (VehicleSuspension.SuspensionOff), and optionally skips VehicleSuspension.SuspensionOn so a driving BTR never
///    registers it (Streets behaviour on every map). Runs on every machine, including Fika clients and headless.
/// 2. Planted tripwires: holds armed wires out of the registry and detects player and bot walk-ins itself once per frame,
///    then calls the game's own BaseTripwire.CollisionEnter (layer filter, bot ignore roll and Fika authority stay vanilla).
/// 3. Post-death transform sync: keeps Player.ArmsLateUpdate's per-frame PhysicsExtensions.Simulation.SyncTransforms
///    running for the local player after the hands controller is gone (bots otherwise sink through the ground).
/// </summary>
internal static class PhysicsGateOpt
{
    public const string DoorDashGuid = "com.tarkin.doordash";

    private const int PosePruneFrames = 600;
    private const int InitialSlots = 64;
    private const int LeakSweepFrameInterval = 30;
    private const float BeltPartVoidTimeoutSec = 15f;
    private const float DoorDashMinSettleSec = 1.5f;
    private const float DoorDashVoidTimeoutSec = 15f;

    private struct TrackedSmallBody
    {
        public Rigidbody Body;
        public int InstanceId;
        public int AddedFrame;
    }

    private struct TrackedBeltPart
    {
        public BeltDetachablePart Part;
        public int InstanceId;
        public float SpawnTime;
    }

    private struct TrackedDoorDashBody
    {
        public Rigidbody Body;
        public int InstanceId;
        public float AddedTime;
    }

    // Everything the detector needs about one planted wire. Pooled BaseTripwire instances get a fresh Wire per Init.
    private sealed class Wire
    {
        public BaseTripwire Logic = null!;
        public Rigidbody Body = null!;
        public CapsuleCollider Capsule = null!;
        public GameObject ArmedObject = null!;      // Capsule.gameObject: active while the wire is armed (HideContent deactivates it)
        public SyncObjectCollisionChecker Checker = null!;
        public bool Held;                           // registry entries removed; the detector owns this wire
        public bool GeometryValid;
        public int TestedFrame = -1;                // last frame this wire completed walk-in testing
        public TripwireMath.Point A, B, Mid;        // world-space segment of the trigger capsule axis
        public float Radius, Reach;                 // Reach: bounding-sphere radius around Mid
        public readonly List<int> Inside = new(4);  // collider instance ids currently touching
    }

    // One alive player's capsule this frame.
    private struct Slot
    {
        public Collider Collider;
        public int Id;
        public TripwireMath.Point A, B, Mid;
        public float Radius, Reach;
        public bool HasPrev;
        public TripwireMath.Point PrevA, PrevB;
        public float Moved;
        public int Steps;
    }

    private struct Pose
    {
        public int Frame;
        public TripwireMath.Point A, B;
    }

    private static bool _initialized;
    private static bool _simulationUpdatePatched;
    private static ManualLogSource? _log;

    private static readonly List<Wire> Wires = new(32);
    private static readonly List<Wire> Armed = new(32);
    private static readonly List<VehicleSuspension> ActiveBtrSuspensions = new(4);
    private static readonly HashSet<int> ReleasedAirdropIds = new();
    private static readonly HashSet<int> SyncedLandedAirdropIds = new();
    private static readonly List<TrackedSmallBody> TrackedSmallPhysicsBodies = new(32);
    private static readonly HashSet<int> TrackedSmallPhysicsBodyIds = new();
    private static readonly List<TrackedBeltPart> TrackedBeltParts = new(16);
    private static readonly HashSet<int> TrackedBeltPartIds = new();
    private static readonly List<TrackedDoorDashBody> TrackedDoorDashBodies = new(8);
    private static readonly HashSet<int> TrackedDoorDashBodyIds = new();
    private static FieldInfo? _doorDashRbField;
    public static long DoorDashBodiesReleased;
    private static Slot[] _slots = new Slot[InitialSlots];
    private static readonly Dictionary<int, Pose> Poses = new(InitialSlots);
    private static readonly List<int> PruneScratch = new(InitialSlots);
    private static int _heldCount;
    private static int _version;
    private static int _lastFrame = -1;
    private static int _lastPruneFrame;
    private static int _lastLeakSweepFrame;
    private static int _prevSlotCount;

    private static bool _heldLogged;
    private static bool _unsupportedColliderLogged;
    private static bool _collisionEnterErrorLogged;
    private static int _postDeathLoggedPlayerId;

    #region Lifecycle

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;

        try
        {
            InstallBtrReleasePatch(harmony);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReleaseParkedBtrPhysics, ex, nameof(InstallBtrReleasePatch));
        }

        try
        {
            InstallBtrSkipPatch(harmony);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SkipBtrSuspension, ex, nameof(InstallBtrSkipPatch));
        }

        try
        {
            InstallTripwirePatches(harmony);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReleaseIdleTripwires, ex, nameof(InstallTripwirePatches));
        }

        try
        {
            InstallPhysicsLeakPatches(harmony);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(InstallPhysicsLeakPatches));
        }

        if (!RuntimeGate.IsHeadless)
        {
            try
            {
                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(Player), nameof(Player.ArmsLateUpdate), new[] { typeof(float) }),
                    nameof(ArmsLateUpdatePrefix));
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.KeepTransformSyncAfterDeath, ex, nameof(Player.ArmsLateUpdate));
            }
        }

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[PhysicsGateOpt] Installed BTR suspension, tripwire, physics entity leak{(RuntimeGate.IsHeadless ? string.Empty : ", and post-death sync")} hooks.");
    }

    /// <summary>
    /// Live transitions after every config or gate change. Off: every held wire registers again so vanilla returns
    /// mid-raid. On: the next Simulation.Update frame holds the planted wires (see <see cref="SimulationUpdatePrefix"/>).
    /// </summary>
    public static void Apply()
    {
        if (!_initialized)
            return;

        if (ActiveBtrSuspensions.Count > 0 && RuntimeGate.GateSkipBtrSuspension)
        {
            try
            {
                ReleaseActiveBtrSuspensions();
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.SkipBtrSuspension, ex, nameof(ReleaseActiveBtrSuspensions));
            }
        }

        if (RuntimeGate.GateFixPhysicsEntityLeaks)
        {
            TrySweepSettledAirdrops();
        }
        else
        {
            ClearTrackedPhysicsLeakMonitors();
        }

        if (_heldCount == 0 || RuntimeGate.GateReleaseIdleTripwires)
            return;

        try
        {
            ResupportHeld();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReleaseIdleTripwires, ex, nameof(Apply));
        }
    }

    public static void OnRaidStart()
    {
        // Wire state is not cleared here: wires planted or replicated (FIKA late join) before OnGameStarted may already
        // be held, and dropping them would leave their bodies unregistered with no walk-in detection. OnRaidEnd owns it.
        _unsupportedColliderLogged = false;
        _postDeathLoggedPlayerId = 0;

        if (ActiveBtrSuspensions.Count > 0 && RuntimeGate.GateSkipBtrSuspension)
        {
            try
            {
                ReleaseActiveBtrSuspensions();
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.SkipBtrSuspension, ex, nameof(ReleaseActiveBtrSuspensions));
            }
        }

        if (RuntimeGate.GateFixPhysicsEntityLeaks)
        {
            TrySweepSettledAirdrops();
        }
    }

    public static void OnRaidEnd(bool preserveLiveWires = false)
    {
        if (!preserveLiveWires)
        {
            ClearState();
            return;
        }

        // Back-to-back raid fallback (missed Dispose): keep live wires replicated before OnGameStarted,
        // pruning only destroyed wires from the previous raid.
        for (int i = Wires.Count - 1; i >= 0; i--)
        {
            Wire wire = Wires[i];
            if (IsWireDestroyed(wire))
            {
                RemoveAt(i);
            }
            else
            {
                wire.Inside.Clear();
                wire.TestedFrame = -1;
            }
        }

        for (int i = ActiveBtrSuspensions.Count - 1; i >= 0; i--)
        {
            if (ActiveBtrSuspensions[i] == null)
                ActiveBtrSuspensions.RemoveAt(i);
        }

        Armed.Clear();
        Poses.Clear();
        ReleasedAirdropIds.Clear();
        SyncedLandedAirdropIds.Clear();
        ClearTrackedPhysicsLeakMonitors();
        if (_prevSlotCount > 0)
        {
            Array.Clear(_slots, 0, _prevSlotCount);
            _prevSlotCount = 0;
        }
        _lastFrame = -1;
        _lastLeakSweepFrame = 0;
        _unsupportedColliderLogged = false;
        _collisionEnterErrorLogged = false;
        _postDeathLoggedPlayerId = 0;
    }

    public static void Shutdown()
    {
        try
        {
            ResupportHeld();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[PhysicsGateOpt] Restoring tripwire registry entries failed: {ex.Message}");
        }

        ClearState();
        _doorDashRbField = null;
        _simulationUpdatePatched = false;
        _initialized = false;
    }

    private static void ClearState()
    {
        Wires.Clear();
        Armed.Clear();
        ActiveBtrSuspensions.Clear();
        ReleasedAirdropIds.Clear();
        SyncedLandedAirdropIds.Clear();
        ClearTrackedPhysicsLeakMonitors();
        Poses.Clear();
        Array.Clear(_slots, 0, _slots.Length);
        _prevSlotCount = 0;
        _heldCount = 0;
        _version++;
        _lastFrame = -1;
        _lastLeakSweepFrame = 0;
        _heldLogged = false;
        _unsupportedColliderLogged = false;
        _collisionEnterErrorLogged = false;
        _postDeathLoggedPlayerId = 0;
    }

    private static void ClearTrackedPhysicsLeakMonitors()
    {
        TrackedSmallPhysicsBodies.Clear();
        TrackedSmallPhysicsBodyIds.Clear();
        TrackedBeltParts.Clear();
        TrackedBeltPartIds.Clear();
        TrackedDoorDashBodies.Clear();
        TrackedDoorDashBodyIds.Clear();
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(PhysicsGateOpt), prefixName)
            ?? throw new MissingMethodException(typeof(PhysicsGateOpt).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {postfixName}.");
        MethodInfo postfix = AccessTools.Method(typeof(PhysicsGateOpt), postfixName)
            ?? throw new MissingMethodException(typeof(PhysicsGateOpt).FullName, postfixName);
        harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }

    private static void PatchFinalizer(Harmony harmony, MethodBase? target, string finalizerName, int priority = Priority.Normal)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {finalizerName}.");
        MethodInfo finalizer = AccessTools.Method(typeof(PhysicsGateOpt), finalizerName)
            ?? throw new MissingMethodException(typeof(PhysicsGateOpt).FullName, finalizerName);
        harmony.Patch(target, finalizer: new HarmonyMethod(finalizer) { priority = priority });
    }

    private static void EnsureSimulationUpdatePatched(Harmony harmony)
    {
        if (_simulationUpdatePatched)
            return;

        PatchPrefix(
            harmony,
            AccessTools.Method(typeof(PhysicsExtensions.Simulation), nameof(PhysicsExtensions.Simulation.Update), Type.EmptyTypes),
            nameof(SimulationUpdatePrefix));
        _simulationUpdatePatched = true;
    }

    #endregion

    #region BTR suspension

    private static void InstallBtrReleasePatch(Harmony harmony)
    {
        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(VehicleSuspension), nameof(VehicleSuspension.SuspensionOff), Type.EmptyTypes),
            nameof(SuspensionOffPostfix));
    }

    private static void InstallBtrSkipPatch(Harmony harmony)
    {
        // Skipping prefix on purpose: replacing SuspensionOn with nothing is what EFT itself does on Streets
        // (EnableSuspensionCoroutine returns early there), so the springs stay inactive and the body stays
        // kinematic and unregistered. The visible BTR's pose comes from the synced spline vehicle, not this body.
        PatchPrefix(
            harmony,
            AccessTools.Method(typeof(VehicleSuspension), nameof(VehicleSuspension.SuspensionOn), Type.EmptyTypes),
            nameof(SuspensionOnPrefix));
    }

    /// <summary>
    /// Runs once per BTR stop. SuspensionOff makes the body kinematic and nothing simulates it afterwards, yet
    /// vanilla never unregisters it; the next SuspensionOn registers it again.
    /// </summary>
    private static void SuspensionOffPostfix(VehicleSuspension __instance)
    {
        UntrackActiveBtrSuspension(__instance);

        if (!RuntimeGate.GateReleaseParkedBtrPhysics)
            return;

        try
        {
            ZeroSuspensionForces(__instance);

            Rigidbody rb = __instance.parentBody;
            if (rb == null)
                return;

            int removed = RemoveAllRegistryEntries(rb);
            if (removed > 0 && Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo(
                    $"[PhysicsGateOpt] BTR suspension released (removed={removed}, registry={PhysicsExtensions.UpdateController._rigidbodies.Count}).");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReleaseParkedBtrPhysics, ex, nameof(SuspensionOffPostfix));
        }
    }

    /// <summary>
    /// Runs once per BTR departure. False skips the original; the prefix itself clears stale spring forces when skipping
    /// so BtrSoundController cannot spam suspension impact thuds after a live mid-raid toggle. When the gate is currently
    /// off (e.g., FIKA Peer Client late-join before OnGameStarted or live toggle off), tracks the suspension so
    /// OnRaidStart/Apply can release it once SkipBtrSuspension becomes active.
    /// </summary>
    private static bool SuspensionOnPrefix(VehicleSuspension __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return true;

        if (!RuntimeGate.GateSkipBtrSuspension)
        {
            if (!RuntimeGate.IsFailed(Settings.SkipBtrSuspension))
                TrackActiveBtrSuspension(__instance);
            return true;
        }

        try
        {
            UntrackActiveBtrSuspension(__instance);
            ZeroSuspensionForces(__instance);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SkipBtrSuspension, ex, nameof(SuspensionOnPrefix));
            return true;
        }
    }

    private static void TrackActiveBtrSuspension(VehicleSuspension? suspension)
    {
        if (suspension == null)
            return;

        for (int i = ActiveBtrSuspensions.Count - 1; i >= 0; i--)
        {
            VehicleSuspension existing = ActiveBtrSuspensions[i];
            if (existing == null)
                ActiveBtrSuspensions.RemoveAt(i);
            else if (ReferenceEquals(existing, suspension))
                return;
        }

        ActiveBtrSuspensions.Add(suspension);
    }

    private static void UntrackActiveBtrSuspension(VehicleSuspension? suspension)
    {
        if (ActiveBtrSuspensions.Count == 0)
            return;

        for (int i = ActiveBtrSuspensions.Count - 1; i >= 0; i--)
        {
            VehicleSuspension existing = ActiveBtrSuspensions[i];
            if (existing == null || ReferenceEquals(existing, suspension))
                ActiveBtrSuspensions.RemoveAt(i);
        }
    }

    /// <summary>
    /// Releases BTR suspensions that entered SuspensionOn while GateSkipBtrSuspension was off (such as a FIKA Peer
    /// Client late-join leg before OnGameStarted or a live toggle from OFF to ON). Leaves <c>suspensionEnabled</c>
    /// intact (matching EFT's own Streets behavior) so BTRView.Update does not re-queue EnableSuspensionCoroutineStart
    /// every frame while driving.
    /// </summary>
    private static void ReleaseActiveBtrSuspensions()
    {
        for (int i = ActiveBtrSuspensions.Count - 1; i >= 0; i--)
        {
            VehicleSuspension suspension = ActiveBtrSuspensions[i];
            ActiveBtrSuspensions.RemoveAt(i);
            if (suspension == null)
                continue;

            SetSpringActive(suspension.springFLeft, false);
            SetSpringActive(suspension.springFRight, false);
            SetSpringActive(suspension.springBLeft, false);
            SetSpringActive(suspension.springBRight, false);
            ZeroSuspensionForces(suspension);

            Rigidbody rb = suspension.parentBody;
            if (rb != null)
            {
                rb.isKinematic = true;
                rb.useGravity = false;
                int removed = RemoveAllRegistryEntries(rb);
                if (removed > 0 && Settings.DetailedPatchLogging.Value)
                {
                    _log?.LogInfo(
                        $"[PhysicsGateOpt] Released active BTR suspension (removed={removed}, registry={PhysicsExtensions.UpdateController._rigidbodies.Count}).");
                }
            }
        }
    }

    private static void SetSpringActive(SuspensionSpring? holder, bool active)
    {
        if (holder != null && holder.spring != null)
            holder.spring.gameObject.SetActive(active);
    }

    private static void ZeroSuspensionForces(VehicleSuspension? suspension)
    {
        if (suspension == null)
            return;

        ZeroSpringForce(suspension.springFLeft);
        ZeroSpringForce(suspension.springFRight);
        ZeroSpringForce(suspension.springBLeft);
        ZeroSpringForce(suspension.springBRight);
    }

    private static void ZeroSpringForce(SuspensionSpring? holder)
    {
        if (holder != null && holder.spring != null)
            holder.spring.SuspensionForce = Vector3.zero;
    }

    #endregion

    #region Tripwire patches

    private static void InstallTripwirePatches(Harmony harmony)
    {
        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(BaseTripwire), nameof(BaseTripwire.Init), new[] { typeof(int), typeof(Vector3), typeof(Vector3) }),
            nameof(TripwireInitPostfix));

        PatchPrefix(
            harmony,
            AccessTools.Method(typeof(BaseTripwire), nameof(BaseTripwire.ReturnToPool), Type.EmptyTypes),
            nameof(TripwireReturnToPoolPrefix));

        EnsureSimulationUpdatePatched(harmony);

        PatchPrefix(
            harmony,
            AccessTools.Method(typeof(SyncObjectCollisionChecker), nameof(SyncObjectCollisionChecker.OnTriggerEnter), new[] { typeof(Collider) }),
            nameof(TriggerEnterPrefix));
    }

    /// <summary>
    /// BaseTripwire.Init: vanilla has just registered the rigidbody. Track the wire and, with the gate on, remove every
    /// registry entry for it. Tracked even with the gate off so turning it on later can still release the wire.
    /// </summary>
    private static void TripwireInitPostfix(BaseTripwire __instance)
    {
        if (RuntimeGate.IsFailed(Settings.ReleaseIdleTripwires))
            return;

        try
        {
            TripwireSynchronizableObject? sync = __instance._tripwireSyncObject;
            if (sync == null)
                throw new InvalidOperationException("tripwire is missing its sync object");

            CapsuleCollider? capsule = sync._collisionCollider;
            Rigidbody? body = __instance.SyncObjectRigidbody;
            if (capsule == null || body == null)
                throw new InvalidOperationException("tripwire is missing its trigger capsule or rigidbody");

            UntrackByLogicOrBody(__instance, body);

            // The relay lives on the component next to _collisionCollider (prefab child ObjectCollision).
            SyncObjectCollisionChecker? checker = capsule.GetComponent<SyncObjectCollisionChecker>();
            if (checker == null)
                checker = capsule.GetComponentInParent<SyncObjectCollisionChecker>();
            if (checker == null)
                throw new InvalidOperationException("tripwire trigger capsule has no SyncObjectCollisionChecker");

            var wire = new Wire
            {
                Logic = __instance,
                Body = body,
                Capsule = capsule,
                ArmedObject = capsule.gameObject,
                Checker = checker,
            };
            Wires.Add(wire);
            _version++;
            if (RuntimeGate.GateReleaseIdleTripwires)
                Release(wire);
        }
        catch (Exception ex)
        {
            FailTripwires(ex, nameof(TripwireInitPostfix));
        }
    }

    /// <summary>
    /// BaseTripwire.ReturnToPool: vanilla deactivates the object and calls SupportRigidbody once more on the inactive
    /// body, which CheckRigidbodiesDone purges by itself.
    /// </summary>
    private static void TripwireReturnToPoolPrefix(BaseTripwire __instance, bool __runOriginal)
    {
        if (!__runOriginal || Wires.Count == 0)
            return;

        try
        {
            Untrack(__instance);
        }
        catch (Exception ex)
        {
            FailTripwires(ex, nameof(TripwireReturnToPoolPrefix));
        }
    }

    /// <summary>
    /// Runs once per frame (PhysicsExtensions.Update -> Simulation.Update), where vanilla would run Physics.Simulate and
    /// deliver its trigger callbacks. Priority.First keeps the detector ahead of other mods' prefixes on this method.
    /// Also drives the throttled 30-frame sweep for sleeping SmallPhysicsObject rigidbodies and void-falling PKM belts.
    /// </summary>
    [HarmonyPriority(Priority.First)]
    private static void SimulationUpdatePrefix()
    {
        bool hasWires = Wires.Count > 0;
        bool hasLeakTracked = TrackedSmallPhysicsBodies.Count > 0
            || TrackedBeltParts.Count > 0
            || TrackedDoorDashBodies.Count > 0;
        if (!hasWires && !hasLeakTracked)
            return;

        int frame = Time.frameCount;
        if (frame == _lastFrame)
            return;
        _lastFrame = frame;

        if (hasWires)
        {
            try
            {
                if (!RuntimeGate.GateReleaseIdleTripwires)
                {
                    // Gate off live: vanilla from now on (re-registered wires hold the step again, the relay is not skipped).
                    if (_heldCount > 0)
                        ResupportHeld();
                }
                else
                {
                    if (_heldCount < Wires.Count)
                        ReleaseUnheld();
                    if (_heldCount > 0)
                        Detect(frame);
                }
            }
            catch (Exception ex)
            {
                FailTripwires(ex, nameof(SimulationUpdatePrefix));
            }
        }

        if (hasLeakTracked)
        {
            try
            {
                SweepTrackedPhysicsLeaks(frame);
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(SweepTrackedPhysicsLeaks));
            }
        }
    }

    /// <summary>
    /// SyncObjectCollisionChecker.OnTriggerEnter. Skipping prefix: intentionally replaces the vanilla relay for player and
    /// bot colliders on wires the frame detector owns, so a step that runs for another holder (a corpse, a grenade)
    /// cannot roll the bot ignore chance or trigger the wire a second time next to the detector. Non-player colliders
    /// pass through to vanilla.
    /// </summary>
    /// <remarks>
    /// PhysicsFixes.ShouldSkipAssembly exempts this assembly from the third-party trigger-listener scan, which is
    /// correct: the detector tests CharacterController capsules by transform math and calls the game's own
    /// BaseTripwire.CollisionEnter, never relying on the HitCollider(16) x Triggers(13) layer pair that EngineFixes
    /// disables.
    /// </remarks>
    private static bool TriggerEnterPrefix(SyncObjectCollisionChecker __instance, Collider colliderComponent, bool __runOriginal)
    {
        if (!__runOriginal || _heldCount == 0 || !RuntimeGate.GateReleaseIdleTripwires || colliderComponent == null)
            return true;

        try
        {
            Wire? wire = FindByChecker(__instance);
            if (wire == null || !wire.Held || wire.TestedFrame != _lastFrame)
                return true;

            // Skip only colliders the detector tested this frame; anything it could not test (disabled, unsupported
            // collider kind, not in AllAlivePlayersList) stays with the vanilla relay.
            if (!Poses.TryGetValue(colliderComponent.GetInstanceID(), out Pose pose) || pose.Frame != _lastFrame)
                return true;
            if (!Singleton<GameWorld>.Instantiated)
                return true;
            if (Singleton<GameWorld>.Instance.GetPlayerByCollider(colliderComponent) == null)
                return true;

            return false;
        }
        catch (Exception ex)
        {
            FailTripwires(ex, nameof(TriggerEnterPrefix));
            return true;
        }
    }

    #endregion

    #region Tripwire tracking and registry

    private static bool IsWireDestroyed(Wire wire) =>
        wire.ArmedObject == null || wire.Capsule == null || wire.Body == null || wire.Logic._tripwireSyncObject == null;

    private static bool IsWireArmed(Wire wire) =>
        wire.Logic._tripwireSyncObject.TripwireState == ETripwireState.Wait
        && wire.Capsule.enabled
        && wire.ArmedObject.activeInHierarchy;

    private static void Untrack(BaseTripwire logic)
    {
        for (int i = Wires.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(Wires[i].Logic, logic))
                RemoveAt(i);
        }
    }

    private static void UntrackByLogicOrBody(BaseTripwire logic, Rigidbody body)
    {
        for (int i = Wires.Count - 1; i >= 0; i--)
        {
            Wire wire = Wires[i];
            if (ReferenceEquals(wire.Logic, logic) || ReferenceEquals(wire.Body, body))
                RemoveAt(i);
        }
    }

    private static void RemoveAt(int index)
    {
        if (Wires[index].Held)
            _heldCount--;
        Wires.RemoveAt(index);
        _version++;
    }

    private static Wire? FindByChecker(SyncObjectCollisionChecker checker)
    {
        for (int i = 0; i < Wires.Count; i++)
        {
            if (ReferenceEquals(Wires[i].Checker, checker))
                return Wires[i];
        }

        return null;
    }

    /// <summary>
    /// Support never deduplicates and Unsupport removes only the first match, so count and remove every entry.
    /// </summary>
    private static int RemoveAllRegistryEntries(Rigidbody rb)
    {
        if (rb == null || !PhysicsExtensions.UpdateController._enabled)
            return 0;

        List<PhysicsExtensions.UpdateController.RigidbodyData> registry = PhysicsExtensions.UpdateController._rigidbodies;
        int matches = 0;
        for (int i = 0; i < registry.Count; i++)
        {
            if (registry[i].rigidbody == rb)
                matches++;
        }

        for (int i = 0; i < matches; i++)
            PhysicsExtensions.UpdateController.UnsupportRigidbody(rb);
        return matches;
    }

    private static int RemoveAllRegistryEntriesNoCheck(Rigidbody rb)
    {
        if (rb == null || !PhysicsExtensions.UpdateController._enabled)
            return 0;

        List<PhysicsExtensions.UpdateController.RigidbodyData> registry = PhysicsExtensions.UpdateController._rigidbodies;
        int removed = 0;
        for (int i = registry.Count - 1; i >= 0; i--)
        {
            if (registry[i].rigidbody == rb)
            {
                registry.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Drops every registry entry for the wire rigidbody and makes this class the wire's detector.</summary>
    private static void Release(Wire wire)
    {
        RemoveAllRegistryEntries(wire.Body);
        wire.Held = true;
        _heldCount++;

        if (!_heldLogged && Settings.DetailedPatchLogging.Value)
        {
            _heldLogged = true;
            _log?.LogInfo(
                $"[PhysicsGateOpt] Holding planted tripwires out of the physics registry (held={_heldCount}, registry={PhysicsExtensions.UpdateController._rigidbodies.Count}).");
        }
    }

    /// <summary>Gate turned on while wires are tracked (planted while it was off, or re-enabled after being off).</summary>
    private static void ReleaseUnheld()
    {
        for (int i = 0; i < Wires.Count; i++)
        {
            if (!Wires[i].Held)
                Release(Wires[i]);
        }
    }

    /// <summary>
    /// Back to vanilla: armed wires register again, once (what BaseTripwire.Init did). Hidden wires (triggered, disarmed,
    /// inert) stay out: nothing needs them, and the game purges them on pool return anyway.
    /// </summary>
    private static void ResupportHeld()
    {
        if (_heldCount == 0)
            return;

        for (int i = 0; i < Wires.Count; i++)
        {
            Wire wire = Wires[i];
            if (!wire.Held)
                continue;
            wire.Held = false;
            wire.Inside.Clear();
            wire.GeometryValid = false;
            wire.TestedFrame = -1;
            if (!IsWireDestroyed(wire) && IsWireArmed(wire))
                PhysicsExtensions.UpdateController.SupportRigidbody(wire.Body);
        }

        _heldCount = 0;
    }

    /// <summary>
    /// Turns the tripwire feature off after a patch-body exception and hands every held wire back to vanilla at once
    /// instead of waiting for the next Apply().
    /// </summary>
    private static void FailTripwires(Exception ex, string context)
    {
        RuntimeGate.Fail(Settings.ReleaseIdleTripwires, ex, context);
        try
        {
            ResupportHeld();
        }
        catch (Exception restoreError)
        {
            _log?.LogWarning($"[PhysicsGateOpt] Restoring tripwire registry entries failed: {restoreError.Message}");
        }
    }

    #endregion

    #region Tripwire detector

    /// <summary>
    /// Never drives a hidden wire: HideContent deactivates ObjectCollision when the wire triggers, is disarmed or goes
    /// inert, and a second SetGrenadeState(true) on such a wire would drop a duplicate grenade.
    /// </summary>
    private static void Detect(int frame)
    {
        Armed.Clear();
        for (int i = 0; i < Wires.Count; i++)
        {
            Wire wire = Wires[i];
            if (IsWireDestroyed(wire))
            {
                // Destroyed with its pool (not returned through ReturnToPool).
                RemoveAt(i--);
                continue;
            }

            if (!wire.Held)
                continue;
            if (!IsWireArmed(wire))
            {
                wire.GeometryValid = false;
                wire.TestedFrame = -1;
                if (wire.Inside.Count > 0)
                    wire.Inside.Clear();
                continue;
            }

            if (!wire.GeometryValid)
                ComputeWireGeometry(wire);
            Armed.Add(wire);
        }

        if (Armed.Count == 0 || !Singleton<GameWorld>.Instantiated)
            return;

        GameWorld? world = Singleton<GameWorld>.Instance;
        if (world == null)
            return;

        int slotCount = BuildSlots(world, frame);
        for (int i = 0; i < Armed.Count; i++)
        {
            if (!TestWire(Armed[i], slotCount, frame))
                break;
        }

        PrunePoses(frame);
    }

    /// <summary>
    /// The trigger capsule is static once SetupStakes has placed and activated it, so its segment is computed on the first
    /// armed frame and kept until the wire is seen hidden.
    /// </summary>
    private static void ComputeWireGeometry(Wire wire)
    {
        CapsuleSegment(wire.Capsule, out wire.A, out wire.B, out wire.Radius);
        wire.Mid = TripwireMath.Midpoint(wire.A, wire.B);
        wire.Reach = TripwireMath.Reach(wire.A, wire.B, wire.Radius);
        wire.GeometryValid = true;
    }

    private static int BuildSlots(GameWorld world, int frame)
    {
        List<Player> players = world.AllAlivePlayersList;
        int count = 0;
        for (int i = 0; i < players.Count; i++)
        {
            Player player = players[i];
            if (player == null)
                continue;
            ICharacterController controller = player.CharacterController;
            if (controller == null)
                continue;
            Collider collider = controller.GetCollider();
            if (collider == null)
                continue;
            // PhysX reports nothing for a disabled collider (BTR passengers, bots created but not yet activated).
            if (!collider.enabled || !collider.gameObject.activeInHierarchy)
                continue;
            if (!TryCapsule(collider, out TripwireMath.Point a, out TripwireMath.Point b, out float radius))
                continue;

            if (count == _slots.Length)
                Array.Resize(ref _slots, _slots.Length * 2);
            int id = collider.GetInstanceID();
            ref Slot slot = ref _slots[count++];
            slot.Collider = collider;
            slot.Id = id;
            slot.A = a;
            slot.B = b;
            slot.Mid = TripwireMath.Midpoint(a, b);
            slot.Radius = radius;
            slot.Reach = TripwireMath.Reach(a, b, radius);
            slot.HasPrev = false;
            slot.Moved = 0f;
            slot.Steps = 1;

            if (Poses.TryGetValue(id, out Pose previous)
                && previous.Frame == frame - 1
                && TripwireMath.TryMeasureMove(previous.A, previous.B, a, b, radius, out float moved, out int steps))
            {
                slot.HasPrev = true;
                slot.PrevA = previous.A;
                slot.PrevB = previous.B;
                slot.Moved = moved;
                slot.Steps = steps;
            }

            Poses[id] = new Pose { Frame = frame, A = a, B = b };
        }

        if (count < _prevSlotCount)
            Array.Clear(_slots, count, _prevSlotCount - count);
        _prevSlotCount = count;

        return count;
    }

    /// <summary>Returns false when the wire list changed while vanilla code ran (the frame's remaining work is abandoned).</summary>
    private static bool TestWire(Wire wire, int slotCount, int frame)
    {
        wire.TestedFrame = frame;
        List<int> inside = wire.Inside;
        // Colliders of players that are no longer alive or listed can not touch anything.
        for (int i = inside.Count - 1; i >= 0; i--)
        {
            if (!Poses.TryGetValue(inside[i], out Pose pose) || pose.Frame != frame)
                inside.RemoveAt(i);
        }

        int startVersion = _version;
        for (int s = 0; s < slotCount; s++)
        {
            ref Slot slot = ref _slots[s];
            int index = inside.IndexOf(slot.Id);

            float reach = TripwireMath.BroadPhaseReach(wire.Reach, slot.Reach, slot.HasPrev ? slot.Moved : 0f);
            if (TripwireMath.DistanceSquared(wire.Mid, slot.Mid) > reach * reach)
            {
                if (index >= 0)
                    inside.RemoveAt(index);
                continue;
            }

            float limit = wire.Radius + slot.Radius;
            float distanceSquared = TripwireMath.SegmentDistanceSquared(wire.A, wire.B, slot.A, slot.B);
            if (index >= 0)
            {
                if (TripwireMath.Transition(true, distanceSquared, limit) == TripwireMath.ContactTransition.Left)
                    inside.RemoveAt(index);
                continue;
            }

            bool overlapping = TripwireMath.Transition(false, distanceSquared, limit) == TripwireMath.ContactTransition.Entered;
            if (!overlapping
                && !(slot.HasPrev && slot.Steps > 1
                    && TripwireMath.SweepHits(wire.A, wire.B, slot.PrevA, slot.PrevB, slot.A, slot.B, slot.Steps, limit)))
            {
                continue;
            }

            // A capsule already touching when the wire arms counts as an enter, as PhysX reports on its first step.
            if (overlapping)
                inside.Add(slot.Id);
            // Vanilla's own filter and consequences: TripwireState None and triggers are rejected, the layer mask and
            // the bot ignore roll apply, then the ISyncEnvironment.TriggerTripwire virtual (Fika authority) runs.
            // An exception from the game's own trigger handling (or FIKA's TriggerTripwire override) is logged once and
            // skipped, as vanilla's OnTriggerEnter would surface it, instead of switching the whole feature off.
            try
            {
                wire.Logic.CollisionEnter(slot.Collider);
            }
            catch (Exception ex)
            {
                if (!_collisionEnterErrorLogged)
                {
                    _collisionEnterErrorLogged = true;
                    _log?.LogWarning($"[PhysicsGateOpt] Tripwire trigger handling threw: {ex}");
                }
            }
            if (_version != startVersion)
                return false;
            if (IsWireDestroyed(wire) || !IsWireArmed(wire))
                break;
        }

        return true;
    }

    private static void PrunePoses(int frame)
    {
        if (frame - _lastPruneFrame < PosePruneFrames)
            return;
        _lastPruneFrame = frame;
        PruneScratch.Clear();
        foreach (KeyValuePair<int, Pose> pair in Poses)
        {
            if (pair.Value.Frame != frame)
                PruneScratch.Add(pair.Key);
        }

        for (int i = 0; i < PruneScratch.Count; i++)
            Poses.Remove(PruneScratch[i]);
    }

    /// <summary>
    /// World-space capsule of a player collider: both runtime collider kinds registered in PlayersColliders. Computed from
    /// fields and the transform, never from Collider.bounds, which comes from PhysX and lags without SyncTransforms.
    /// </summary>
    private static bool TryCapsule(Collider collider, out TripwireMath.Point a, out TripwireMath.Point b, out float radius)
    {
        if (collider is CapsuleCollider capsule)
        {
            CapsuleSegment(capsule, out a, out b, out radius);
            return true;
        }

        // PlayerCharacterController wraps Unity's CharacterController: an upright capsule that ignores rotation.
        if (collider is UnityEngine.CharacterController controller)
        {
            Transform transform = controller.transform;
            Vector3 scale = transform.lossyScale;
            float half = TripwireMath.CapsuleHalfSegment(
                controller.radius, controller.height, scale.y, Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)), out radius);
            Vector3 center = transform.position + Vector3.Scale(controller.center, scale);
            a = ToPoint(center - Vector3.up * half);
            b = ToPoint(center + Vector3.up * half);
            return true;
        }

        if (!_unsupportedColliderLogged && Settings.DetailedPatchLogging.Value)
        {
            _unsupportedColliderLogged = true;
            _log?.LogInfo($"[PhysicsGateOpt] Unsupported player collider {collider.GetType().FullName}; such players are not tested against tripwires.");
        }

        a = default;
        b = default;
        radius = 0f;
        return false;
    }

    private static void CapsuleSegment(CapsuleCollider capsule, out TripwireMath.Point a, out TripwireMath.Point b, out float radius)
    {
        Transform transform = capsule.transform;
        Vector3 scale = transform.lossyScale;
        Vector3 axis;
        float axisScale;
        float crossScale;
        switch (capsule.direction)
        {
            case 0:
                axis = transform.right;
                axisScale = scale.x;
                crossScale = Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z));
                break;
            case 1:
                axis = transform.up;
                axisScale = scale.y;
                crossScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
                break;
            default:
                axis = transform.forward;
                axisScale = scale.z;
                crossScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
                break;
        }

        float half = TripwireMath.CapsuleHalfSegment(capsule.radius, capsule.height, axisScale, crossScale, out radius);
        Vector3 center = transform.TransformPoint(capsule.center);
        a = ToPoint(center - axis * half);
        b = ToPoint(center + axis * half);
    }

    private static TripwireMath.Point ToPoint(Vector3 v) => new(v.x, v.y, v.z);

    #endregion

    #region Physics entity leak fixes (Grenades, Airdrops, SmallPhysicsObject, BeltDetachablePart, CorpseRagdoll)

    private static void InstallPhysicsLeakPatches(Harmony harmony)
    {
        // 1B: Guarantee exploded grenades clean up even if Explosion() throws downstream (void finalizer -> rethrow).
        PatchFinalizer(
            harmony,
            AccessTools.Method(typeof(Grenade), nameof(Grenade.InvokeBlowUpEvent), Type.EmptyTypes),
            nameof(GrenadeInvokeBlowUpFinalizer),
            Priority.Last);

        // 1C-1: Hardened ServerAirDrop physics release (keep SupportRigidbody while descending; release on Contact/Landed).
        PatchPrefix(
            harmony,
            AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.Init), new[] { typeof(int), typeof(Vector3), typeof(Vector3) }),
            nameof(ServerAirDropInitPrefix));

        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.CollisionEnter), new[] { typeof(Collider) }),
            nameof(ServerAirDropCollisionEnterPostfix));

        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.ManualUpdate), new[] { typeof(float) }),
            nameof(ServerAirDropManualUpdatePostfix));

        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.ReturnToPool), Type.EmptyTypes),
            nameof(ServerAirDropReturnToPoolPostfix));

        // 1C-2: Release sleeping infinite-lifetime (TimeOfLife <= 0f) SmallPhysicsObject rigidbodies.
        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(SmallPhysicsObject), nameof(SmallPhysicsObject.PlayCollision), new[] { typeof(Vector3), typeof(Vector3), typeof(float) }),
            nameof(SmallPhysicsPlayCollisionPostfix));

        // 1C-3: Timeout PKM ammo belt detachable parts that fall into the void without colliding.
        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(BeltDetachablePart), nameof(BeltDetachablePart.Spawn), Type.EmptyTypes),
            nameof(BeltDetachablePartSpawnPostfix));

        EnsureSimulationUpdatePatched(harmony);

        // 1C-4: Clear interpolation on settled kinematic corpse ragdoll rigidbodies (never shortens settle timers).
        PatchPostfix(
            harmony,
            AccessTools.Method(typeof(CorpseRagdoll), nameof(CorpseRagdoll.StopRigidbody), new[] { typeof(Rigidbody) }),
            nameof(CorpseRagdollStopRigidbodyPostfix));

        // 1C-5: Optional compatibility guard for tarkin.doordash PhysicalDoor rigidbody leak.
        InstallDoorDashLeakPatch(harmony);
    }

    private static void InstallDoorDashLeakPatch(Harmony harmony)
    {
        try
        {
            if (!Chainloader.PluginInfos.TryGetValue(DoorDashGuid, out PluginInfo? doorDashInfo)
                || doorDashInfo?.Instance == null)
            {
                return;
            }

            Type? physicalDoorType = doorDashInfo.Instance.GetType().Assembly.GetType("tarkin.doordash.PhysicalDoor", throwOnError: false);
            MethodInfo? startMethod = physicalDoorType != null ? AccessTools.Method(physicalDoorType, "Start", Type.EmptyTypes) : null;
            FieldInfo? rbField = physicalDoorType != null ? AccessTools.Field(physicalDoorType, "rb") : null;
            if (startMethod == null || rbField == null || rbField.FieldType != typeof(Rigidbody))
            {
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[PhysicsGateOpt] tarkin.doordash detected but PhysicalDoor.Start/rb layout differs; skipping DoorDash leak guard.");
                return;
            }

            _doorDashRbField = rbField;
            PatchPostfix(harmony, startMethod, nameof(DoorDashPhysicalDoorStartPostfix));
            if (Settings.DetailedPatchLogging.Value)
                _log?.LogInfo("[PhysicsGateOpt] Installed tarkin.doordash PhysicalDoor sleeping-rigidbody leak guard.");
        }
        catch (Exception ex)
        {
            _doorDashRbField = null;
            _log?.LogWarning($"[PhysicsGateOpt] Skipping tarkin.doordash leak guard: {ex.Message}");
        }
    }

    private static void DoorDashPhysicalDoorStartPostfix(object __instance)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks || __instance == null || _doorDashRbField == null)
            return;

        try
        {
            if (_doorDashRbField.GetValue(__instance) is not Rigidbody rb
                || rb == null
                || !rb.gameObject.activeInHierarchy)
            {
                return;
            }

            int id = rb.GetInstanceID();
            if (TrackedDoorDashBodyIds.Add(id))
            {
                TrackedDoorDashBodies.Add(new TrackedDoorDashBody
                {
                    Body = rb,
                    InstanceId = id,
                    AddedTime = Time.time,
                });
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(DoorDashPhysicalDoorStartPostfix));
        }
    }

    /// <summary>
    /// Void-returning Harmony finalizer on <c>EFT.Grenade.InvokeBlowUpEvent()</c> (Harmony emits <c>rethrow</c>,
    /// preserving the exact original stack trace). Zero cost on the normal non-throwing path; when <c>Explosion()</c>
    /// throws, clears <c>_needExplodeByContact</c> so impact grenades cannot re-trigger every frame and completes
    /// <c>OnExplosion()</c> / rigidbody cleanup so the grenade never locks <c>Physics.Simulate</c> ON for the raid.
    /// </summary>
    private static void GrenadeInvokeBlowUpFinalizer(Grenade __instance, Exception? __exception)
    {
        if (__exception == null || !RuntimeGate.GateFixPhysicsEntityLeaks)
            return;

        try
        {
            if (ReferenceEquals(__instance, null))
                return;

            __instance._needExplodeByContact = false;

            if (__instance == null)
                return;

            if (__instance is SmokeGrenade smoke)
            {
                try
                {
                    smoke.OnExplosion();
                }
                catch
                {
                }

                if (smoke != null && !smoke.isActiveAndEnabled && smoke.Rigidbody != null)
                {
                    RemoveAllRegistryEntries(smoke.Rigidbody);
                }
            }
            else
            {
                Rigidbody? rb = __instance.Rigidbody;
                try
                {
                    __instance.OnExplosion();
                }
                catch
                {
                    if (rb != null)
                        RemoveAllRegistryEntries(rb);
                    else if (PhysicsExtensions.UpdateController._enabled)
                        PhysicsExtensions.UpdateController.CheckRigidbodiesDone();

                    if (__instance != null)
                        UnityEngine.Object.Destroy(__instance.gameObject);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(GrenadeInvokeBlowUpFinalizer));
        }
    }

    private static void ServerAirDropInitPrefix(ServerAirDrop __instance)
    {
        try
        {
            if (__instance == null || __instance._syncObject == null)
                return;

            Transform? tr = __instance.SyncObjectTransform;
            if (tr == null)
                return;

            int id = tr.GetInstanceID();
            ReleasedAirdropIds.Remove(id);
            SyncedLandedAirdropIds.Remove(id);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(ServerAirDropInitPrefix));
        }
    }

    private static void ServerAirDropCollisionEnterPostfix(ServerAirDrop __instance)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks)
            return;

        try
        {
            ReleaseAirdropIfSettled(__instance, forceSettled: false);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(ServerAirDropCollisionEnterPostfix));
        }
    }

    private static void ServerAirDropManualUpdatePostfix(ServerAirDrop __instance)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks)
            return;

        try
        {
            ReleaseAirdropIfSettled(__instance, forceSettled: false);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(ServerAirDropManualUpdatePostfix));
        }
    }

    private static void ServerAirDropReturnToPoolPostfix(ServerAirDrop __instance)
    {
        try
        {
            if (__instance == null || __instance._syncObject == null)
                return;

            Transform? tr = __instance.SyncObjectTransform;
            if (tr != null)
            {
                int id = tr.GetInstanceID();
                ReleasedAirdropIds.Remove(id);
                SyncedLandedAirdropIds.Remove(id);
            }

            if (!RuntimeGate.GateFixPhysicsEntityLeaks)
                return;

            Rigidbody? rb = __instance.SyncObjectRigidbody;
            if (rb != null)
                RemoveAllRegistryEntries(rb);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(ServerAirDropReturnToPoolPostfix));
        }
    }

    private static void TrySweepSettledAirdrops()
    {
        if (!Singleton<GameWorld>.Instantiated)
            return;

        try
        {
            GameWorld? world = Singleton<GameWorld>.Instance;
            if (world == null)
                return;

            SynchronizableObjectLogicProcessor? primary = world.SynchronizableObjectLogicProcessor;
            SweepSynchronizableProcessorAirdrops(primary);

            SynchronizableObjectLogicProcessor? client = (world as ClientGameWorld)?.ClientSynchronizableObjectLogicProcessor;
            if (client != null && !ReferenceEquals(client, primary))
                SweepSynchronizableProcessorAirdrops(client);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(TrySweepSettledAirdrops));
        }
    }

    private static void SweepSynchronizableProcessorAirdrops(SynchronizableObjectLogicProcessor? processor)
    {
        if (processor == null)
            return;

        SweepSynchronizableListAirdrops(processor._activeSynchronizableObjects);
        SweepSynchronizableListAirdrops(processor._staticSynchronizableObjects);
    }

    private static void SweepSynchronizableListAirdrops(List<SynchronizableObject>? list)
    {
        if (list == null || list.Count == 0)
            return;

        for (int i = 0; i < list.Count; i++)
        {
            SynchronizableObject? syncObj = list[i];
            if (syncObj == null)
                continue;

            ISynchronizableLogic? logic = syncObj.Logic;
            if (logic is ClientAirDrop clientDrop && clientDrop.OfflineServerLogic != null)
            {
                ReleaseAirdropIfSettled(clientDrop.OfflineServerLogic, forceSettled: syncObj.IsStatic);
            }
            else if (logic is ServerAirDrop serverDrop)
            {
                ReleaseAirdropIfSettled(serverDrop, forceSettled: syncObj.IsStatic);
            }
        }
    }

    private static void ReleaseAirdropIfSettled(ServerAirDrop? airdrop, bool forceSettled)
    {
        if (airdrop == null || airdrop._syncObject == null)
            return;

        EAirdropFallingStage stage = airdrop._fallingStage;
        bool landed = stage == EAirdropFallingStage.Landed || forceSettled;
        bool settled = !airdrop._descending
            || stage == EAirdropFallingStage.Contact
            || landed;
        if (!settled)
            return;

        Transform? tr = airdrop.SyncObjectTransform;
        if (tr == null)
            return;

        int id = tr.GetInstanceID();
        bool needRelease = ReleasedAirdropIds.Add(id);
        bool needSync = landed && SyncedLandedAirdropIds.Add(id);
        if (!needRelease && !needSync)
            return;

        if (needSync)
            PhysicsExtensions.Simulation.SyncTransforms();

        if (needRelease)
        {
            Rigidbody? rb = airdrop.SyncObjectRigidbody;
            if (rb != null)
            {
                int removed = RemoveAllRegistryEntries(rb);
                if (removed > 0 && Settings.DetailedPatchLogging.Value)
                {
                    _log?.LogInfo(
                        $"[PhysicsGateOpt] Released settled airdrop rigidbody (stage={stage}, removed={removed}, registry={PhysicsExtensions.UpdateController._rigidbodies.Count}).");
                }
            }
        }
    }

    private static void SmallPhysicsPlayCollisionPostfix(SmallPhysicsObject __instance)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks || __instance == null || __instance.TimeOfLife > 0f)
            return;

        try
        {
            List<Rigidbody>? bodies = __instance.Rigidbodies;
            if (bodies == null || bodies.Count == 0)
                return;

            int frame = Time.frameCount;
            for (int i = 0; i < bodies.Count; i++)
            {
                Rigidbody? rb = bodies[i];
                if (rb == null || !rb.gameObject.activeInHierarchy)
                    continue;

                int id = rb.GetInstanceID();
                if (TrackedSmallPhysicsBodyIds.Add(id))
                {
                    TrackedSmallPhysicsBodies.Add(new TrackedSmallBody
                    {
                        Body = rb,
                        InstanceId = id,
                        AddedFrame = frame,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(SmallPhysicsPlayCollisionPostfix));
        }
    }

    private static void BeltDetachablePartSpawnPostfix(BeltDetachablePart __instance)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks || __instance == null)
            return;

        try
        {
            int id = __instance.GetInstanceID();
            if (TrackedBeltPartIds.Add(id))
            {
                TrackedBeltParts.Add(new TrackedBeltPart
                {
                    Part = __instance,
                    InstanceId = id,
                    SpawnTime = Time.time,
                });
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(BeltDetachablePartSpawnPostfix));
        }
    }

    private static void SweepTrackedPhysicsLeaks(int frame)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks)
        {
            ClearTrackedPhysicsLeakMonitors();
            return;
        }

        if (frame - _lastLeakSweepFrame < LeakSweepFrameInterval)
            return;
        _lastLeakSweepFrame = frame;

        bool anyRegistryDirty = false;

        if (TrackedSmallPhysicsBodies.Count > 0 && PhysicsExtensions.Simulation.CanRunSimulate)
        {
            for (int i = TrackedSmallPhysicsBodies.Count - 1; i >= 0; i--)
            {
                TrackedSmallBody entry = TrackedSmallPhysicsBodies[i];
                Rigidbody rb = entry.Body;
                if (rb == null)
                {
                    TrackedSmallPhysicsBodies.RemoveAt(i);
                    TrackedSmallPhysicsBodyIds.Remove(entry.InstanceId);
                    anyRegistryDirty = true;
                    continue;
                }

                if (!rb.gameObject.activeInHierarchy || (frame > entry.AddedFrame && rb.IsSleeping()))
                {
                    TrackedSmallPhysicsBodies.RemoveAt(i);
                    TrackedSmallPhysicsBodyIds.Remove(entry.InstanceId);
                    if (RemoveAllRegistryEntriesNoCheck(rb) > 0)
                        anyRegistryDirty = true;
                }
            }
        }

        if (TrackedBeltParts.Count > 0)
        {
            float now = Time.time;
            for (int i = TrackedBeltParts.Count - 1; i >= 0; i--)
            {
                TrackedBeltPart entry = TrackedBeltParts[i];
                BeltDetachablePart part = entry.Part;
                if (part == null || !part.gameObject.activeInHierarchy || part._collided)
                {
                    TrackedBeltParts.RemoveAt(i);
                    TrackedBeltPartIds.Remove(entry.InstanceId);
                    continue;
                }

                float timeoutSec = Mathf.Max(BeltPartVoidTimeoutSec, part._beltLifetime + 10f);
                if (now - entry.SpawnTime >= timeoutSec)
                {
                    TrackedBeltParts.RemoveAt(i);
                    TrackedBeltPartIds.Remove(entry.InstanceId);

                    Rigidbody rb = part._rigidbody;
                    if (rb != null)
                        RemoveAllRegistryEntriesNoCheck(rb);

                    UnityEngine.Object.Destroy(part.gameObject);
                    anyRegistryDirty = true;
                }
            }
        }

        if (TrackedDoorDashBodies.Count > 0)
        {
            float now = Time.time;
            bool canSim = PhysicsExtensions.Simulation.CanRunSimulate;
            for (int i = TrackedDoorDashBodies.Count - 1; i >= 0; i--)
            {
                TrackedDoorDashBody entry = TrackedDoorDashBodies[i];
                Rigidbody rb = entry.Body;
                if (rb == null)
                {
                    TrackedDoorDashBodies.RemoveAt(i);
                    TrackedDoorDashBodyIds.Remove(entry.InstanceId);
                    anyRegistryDirty = true;
                    continue;
                }

                float age = now - entry.AddedTime;
                if (!canSim && age >= DoorDashMinSettleSec)
                {
                    TrackedDoorDashBodies.RemoveAt(i);
                    TrackedDoorDashBodyIds.Remove(entry.InstanceId);
                    continue;
                }

                bool active = rb.gameObject.activeInHierarchy;
                bool settled = !active || (canSim && age >= DoorDashMinSettleSec && (rb.IsSleeping() || age >= DoorDashVoidTimeoutSec));
                if (settled)
                {
                    TrackedDoorDashBodies.RemoveAt(i);
                    TrackedDoorDashBodyIds.Remove(entry.InstanceId);
                    int removed = RemoveAllRegistryEntriesNoCheck(rb);
                    if (removed > 0)
                    {
                        DoorDashBodiesReleased++;
                        anyRegistryDirty = true;
                        if (Settings.DetailedPatchLogging.Value)
                        {
                            _log?.LogInfo(
                                $"[PhysicsGateOpt] Released settled DoorDash PhysicalDoor rigidbody (age={age:F1}s, active={active}, removed={removed}).");
                        }
                    }
                }
            }
        }

        if (anyRegistryDirty && PhysicsExtensions.UpdateController._enabled)
        {
            PhysicsExtensions.UpdateController.CheckRigidbodiesDone();
        }
    }

    private static void CorpseRagdollStopRigidbodyPostfix(Rigidbody rigidbody)
    {
        if (!RuntimeGate.GateFixPhysicsEntityLeaks)
            return;

        try
        {
            if (rigidbody != null && rigidbody.interpolation != RigidbodyInterpolation.None)
                rigidbody.interpolation = RigidbodyInterpolation.None;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPhysicsEntityLeaks, ex, nameof(CorpseRagdollStopRigidbodyPostfix));
        }
    }

    #endregion

    #region Post-death transform sync

    /// <summary>
    /// EFT runs with Physics.autoSyncTransforms off, and its only per-frame sync is Player.ArmsLateUpdate, which calls
    /// PhysicsExtensions.Simulation.SyncTransforms() for the local player only while _handsController != null. When the
    /// local player dies holding an item and that item is looted from the corpse, Player.ReleaseHand destroys the
    /// controller and nothing creates a new one, so no PhysX pose follows its transform for the rest of the raid.
    /// Non-skipping prefix: syncs in exactly the slot vanilla used, only when the controller is already gone, so the
    /// original's own sync branch cannot run in the same call (no double sync).
    /// </summary>
    private static void ArmsLateUpdatePrefix(Player __instance, bool __runOriginal)
    {
        if (!__runOriginal || !RuntimeGate.GateKeepTransformSyncAfterDeath)
            return;

        try
        {
            if (!__instance.IsYourPlayer)
                return;
            // Unity null, the same test as vanilla's guard: a destroyed controller counts as gone.
            if (__instance._handsController != null)
                return;

            PhysicsExtensions.Simulation.SyncTransforms();

            int playerId = __instance.GetInstanceID();
            if (_postDeathLoggedPlayerId != playerId && Settings.DetailedPatchLogging.Value)
            {
                _postDeathLoggedPlayerId = playerId;
                _log?.LogInfo(
                    $"[PhysicsGateOpt] Local player's hands controller is gone; keeping the per-frame transform sync running (registry={PhysicsExtensions.UpdateController._rigidbodies.Count}).");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.KeepTransformSyncAfterDeath, ex, nameof(ArmsLateUpdatePrefix));
        }
    }

    #endregion
}
