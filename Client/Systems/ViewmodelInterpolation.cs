using System;
using System.Reflection;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.Animations.NewRecoil;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Interpolates EFT's 50 Hz first-person procedural effector layer between fixed ticks for the local player.
/// Player.FixedUpdate only counts ticks; Player.VisualPass then runs ProceduralWeaponAnimation.ProcessEffectors once
/// per frame, which simulates every pending tick and then turns the simulated state into transforms. Above 50 fps
/// consecutive frames therefore present the same state and the viewmodel steps.
///
/// Mechanism: the last statement of the tick loop is HandsContainer.CameraPosition.FixedUpdate, so a postfix on
/// Spring.FixedUpdate that matches that one spring instance snapshots the whole swap set after every tick (prev =
/// previous tick, cur = this tick). A postfix on the strategy's ProcessEffectors (after the tick loop, before any
/// Apply*) writes lerp(prev, cur, alpha) into the swap set, so every Apply* reads the blended pose. The swap set is
/// displayed state only: Spring.Current x4, SwaySpring._pPos, the new-recoil Current/Offset values, WeaponRecoil value
/// processes and the TurnAway pose. Velocities, force accumulators, update flags and every Transform are never touched.
///
/// Restore rule: a postfix on ProceduralWeaponAnimation.LateTransformations (after the last Apply*) writes
/// field = cur + (fieldNow - blendedWritten), which is exactly cur (the simulated state) when nothing else changed the
/// field. The same restore runs first in the next ProcessEffectors, in <see cref="Apply"/> when the gate is off,
/// on raid end, on shutdown and on failure, so a swap never outlives its frame.
///
/// Scope: the local first-person player only (GameWorld.MainPlayer's animation, first-person point of view, with a
/// first-person, mounting or stationary strategy). Bots and observed players are never swapped. History restarts
/// (prev = cur) wherever the swap set is discontinuous: new animation, strategy, hands container, recoil effect,
/// recoil value array or hands controller, teleport, fixed time step change, point of view leaving first person,
/// feature (re)enabled.
/// </summary>
internal static class ViewmodelInterpolation
{
    // Swap set slots. The recoil slots are only valid while a NewRecoilShotEffect is the live recoil effect.
    private const int HandsPositionSlot = 0;
    private const int HandsRotationSlot = 1;
    private const int CameraRotationSlot = 2;
    private const int CameraPositionSlot = 3;
    private const int SwaySlot = 4;
    private const int TurnPositionSlot = 5;
    private const int TurnRotationSlot = 6;
    private const int TurnCameraShiftSlot = 7;
    private const int TurnLElbowShiftSlot = 8;
    private const int TurnRElbowShiftSlot = 9;
    private const int BaseSlotCount = 10;
    private const int RecoilHandPositionCurrentSlot = 10;
    private const int RecoilHandPositionOffsetSlot = 11;
    private const int RecoilHandRotationCurrentSlot = 12;
    private const int RecoilHandRotationOffsetSlot = 13;
    private const int RecoilCameraRotationCurrentSlot = 14;
    private const int SlotCount = 15;

    private static bool _initialized;
    private static ManualLogSource? _log;

    // Tracked identities. A change of any of them restarts the history.
    private static ProceduralWeaponAnimation? _trackedPwa;
    private static IProceduralAnimationStrategy? _trackedStrategy;
    private static PlayerSpring? _trackedHands;
    private static Player.AbstractHandsController? _trackedController;
    private static NewRecoilShotEffect? _trackedEffect;
    private static WeaponRecoilValue[]? _trackedValues;

    // Effector objects of the tracked animation; valid whenever _trackedPwa is set (the recoil ones only with _trackedEffect).
    private static Spring _handsPosition = null!;
    private static Spring _handsRotation = null!;
    private static Spring _cameraRotation = null!;
    private static Spring _cameraPosition = null!;
    private static BetterSpring _sway = null!;
    private static TurnAwayEffector _turnAway = null!;
    private static RecoilProcessBase? _handPositionRecoil;
    private static RecoilProcessBase? _handRotationRecoil;
    private static RecoilProcessBase? _cameraRotationRecoil;
    private static float _trackedFixedStep;

    // Per-frame bracket state. _tickSpring is only set between the ProcessEffectors prefix and postfix.
    private static ProceduralWeaponAnimation? _activePwa;
    private static Spring? _tickSpring;
    private static bool _swapped;

    // Snapshots. prev/cur trade places on every tick; _history counts snapshots since the last reset (blend needs 2).
    // LiveBeforeSwap preserves any between-frame writes (such as BreathEffector.OnShot or ResetSpring) across 0-tick frames.
    private static Vector3[] _prev = new Vector3[SlotCount];
    private static Vector3[] _cur = new Vector3[SlotCount];
    private static readonly Vector3[] LiveBeforeSwap = new Vector3[SlotCount];
    private static readonly Vector3[] Blended = new Vector3[SlotCount];
    private static readonly Vector3[] Now = new Vector3[SlotCount];
    private static Vector3[] _valuesPrev = Array.Empty<Vector3>();
    private static Vector3[] _valuesCur = Array.Empty<Vector3>();
    private static Vector3[] _valuesLiveBeforeSwap = Array.Empty<Vector3>();
    private static Vector3[] _valuesBlended = Array.Empty<Vector3>();
    private static Vector3[] _valuesNow = Array.Empty<Vector3>();
    private static int _history;
    private static float _lastTickFixedTime = float.NaN;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;

        try
        {
            // Resolve every target first so a miss patches nothing.
            MethodBase[] processEffectors =
            {
                ResolveProcessEffectors(typeof(FirstPersonStrategy)),
                ResolveProcessEffectors(typeof(MountingStrategy)),
                ResolveProcessEffectors(typeof(StationaryStrategy)),
            };
            MethodBase springFixedUpdate = AccessTools.Method(typeof(Spring), nameof(Spring.FixedUpdate), new[] { typeof(float), typeof(int) })
                ?? throw new MissingMethodException(typeof(Spring).FullName, nameof(Spring.FixedUpdate));
            MethodBase lateTransformations = AccessTools.Method(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.LateTransformations), new[] { typeof(float) })
                ?? throw new MissingMethodException(typeof(ProceduralWeaponAnimation).FullName, nameof(ProceduralWeaponAnimation.LateTransformations));
            MethodBase teleport = AccessTools.Method(typeof(Player), nameof(Player.Teleport), new[] { typeof(Vector3), typeof(bool) })
                ?? throw new MissingMethodException(typeof(Player).FullName, nameof(Player.Teleport));

            var effectorsPrefix = new HarmonyMethod(PatchMethod(nameof(ProcessEffectorsPrefix)));
            var effectorsPostfix = new HarmonyMethod(PatchMethod(nameof(ProcessEffectorsPostfix)));
            var effectorsFinalizer = new HarmonyMethod(PatchMethod(nameof(ProcessEffectorsFinalizer)));
            foreach (MethodBase target in processEffectors)
                harmony.Patch(target, prefix: effectorsPrefix, postfix: effectorsPostfix, finalizer: effectorsFinalizer);

            PatchPostfix(harmony, springFixedUpdate, nameof(SpringFixedUpdatePostfix));
            PatchPostfix(harmony, lateTransformations, nameof(LateTransformationsPostfix));
            PatchPostfix(harmony, teleport, nameof(TeleportPostfix));

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo("[ViewmodelInterpolation] Installed 6 viewmodel interpolation hooks.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SmoothViewmodelSway, ex, nameof(ViewmodelInterpolation));
        }
    }

    /// <summary>
    /// Live off-transition: with the gate off, a pending swap is put back and all tracked state is dropped, so the next
    /// frame runs vanilla and re-enabling starts from a fresh history.
    /// </summary>
    public static void Apply()
    {
        if (RuntimeGate.GateSmoothViewmodelSway)
            return;

        try
        {
            Release();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SmoothViewmodelSway, ex, nameof(Apply));
        }
    }

    public static void OnRaidStart()
    {
        ReleaseSafe();
    }

    public static void OnRaidEnd()
    {
        ReleaseSafe();
    }

    public static void Shutdown()
    {
        ReleaseSafe();
        _initialized = false;
    }

    private static MethodInfo PatchMethod(string name) =>
        AccessTools.Method(typeof(ViewmodelInterpolation), name)
        ?? throw new MissingMethodException(typeof(ViewmodelInterpolation).FullName, name);

    private static void PatchPostfix(Harmony harmony, MethodBase target, string postfixName)
    {
        harmony.Patch(target, postfix: new HarmonyMethod(PatchMethod(postfixName)));
    }

    /// <summary>
    /// The three strategies that run the per-tick effector loop for the local player share this signature
    /// (IProceduralAnimationStrategy).
    /// </summary>
    private static MethodBase ResolveProcessEffectors(Type strategy) =>
        AccessTools.Method(strategy, nameof(IProceduralAnimationStrategy.ProcessEffectors), new[] { typeof(ProceduralWeaponAnimation), typeof(float), typeof(int) })
        ?? throw new MissingMethodException(strategy.FullName, nameof(IProceduralAnimationStrategy.ProcessEffectors));

    /// <summary>Puts a pending swap back, then drops every reference and the history.</summary>
    private static void Release()
    {
        try
        {
            RestoreSwapped();
        }
        finally
        {
            ClearState();
        }
    }

    /// <summary>Release for lifecycle callbacks that must not throw (raid end, shutdown).</summary>
    private static void ReleaseSafe()
    {
        try
        {
            Release();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[ViewmodelInterpolation] Restoring the swapped state failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Patch-boundary failure: restore a pending swap as far as possible, drop all state and latch the feature off.
    /// </summary>
    private static void Fail(Exception ex, string context)
    {
        try
        {
            Release();
        }
        catch (Exception restoreEx)
        {
            _log?.LogWarning($"[ViewmodelInterpolation] Restoring the swapped state after a failure failed: {restoreEx.Message}");
        }

        RuntimeGate.Fail(Settings.SmoothViewmodelSway, ex, context);
    }

    /// <summary>Drops every reference and the history. Callers restore a pending swap first.</summary>
    private static void ClearState()
    {
        _swapped = false;
        _activePwa = null;
        _tickSpring = null;
        _trackedPwa = null;
        _trackedStrategy = null;
        _trackedHands = null;
        _trackedController = null;
        _trackedEffect = null;
        _trackedValues = null;

        // Non-null by invariant while _trackedPwa is set; nothing reads them once it is null.
        _handsPosition = null!;
        _handsRotation = null!;
        _cameraRotation = null!;
        _cameraPosition = null!;
        _sway = null!;
        _turnAway = null!;
        _handPositionRecoil = null;
        _handRotationRecoil = null;
        _cameraRotationRecoil = null;
        _trackedFixedStep = 0f;
        _history = ViewmodelBlendMath.NoHistory;
        _lastTickFixedTime = float.NaN;
    }

    // Prefix on every strategy that runs the tick loop: a swap that outlived its frame is put back, then the tick bracket
    // opens for the local player only. Postfix and Spring.FixedUpdate only act inside that bracket.
    private static void ProcessEffectorsPrefix(
        IProceduralAnimationStrategy __instance,
        ProceduralWeaponAnimation pwa,
        float deltaTime,
        int nFixedFrames,
        bool __runOriginal)
    {
        try
        {
            RestoreSwapped();
            _activePwa = null;
            _tickSpring = null;

            if (!RuntimeGate.GateSmoothViewmodelSway)
            {
                if (!ReferenceEquals(_trackedPwa, null))
                    ClearState();
                return;
            }

            if (!__runOriginal || nFixedFrames < 0 || Mathf.Approximately(deltaTime, 0f))
                return;

            if (!IsMainPlayerAnimation(pwa, out Player? player))
                return;

            if (!pwa.enabled)
                return;

            // PWA.PointOfView keeps a mounting or stationary strategy when the view leaves first person; nothing is
            // presented then, and the ticks that run meanwhile would leave the history stale.
            if (pwa.PointOfView != EPointOfView.FirstPerson)
            {
                _history = ViewmodelBlendMath.NoHistory;
                return;
            }

            PlayerSpring? hands = pwa.HandsContainer;
            if (hands == null || hands.WeaponRootAnim == null)
            {
                _history = ViewmodelBlendMath.NoHistory;
                return;
            }

            if (!Track(__instance, pwa, player!))
            {
                _history = ViewmodelBlendMath.NoHistory;
                return;
            }

            _activePwa = pwa;
            _tickSpring = _cameraPosition;
        }
        catch (Exception ex)
        {
            Fail(ex, nameof(ProcessEffectorsPrefix));
        }
    }

    /// <summary>
    /// True when the main player owns <paramref name="pwa"/>. A first-person strategy is only allocated for first-person
    /// views, but observed or spectated players must never be swapped.
    /// </summary>
    private static bool IsMainPlayerAnimation(ProceduralWeaponAnimation pwa, out Player? player)
    {
        player = null;
        if (pwa == null || !Singleton<GameWorld>.Instantiated)
            return false;

        GameWorld world = Singleton<GameWorld>.Instance;
        if (world == null)
            return false;

        Player main = world.MainPlayer;
        if (main == null || !ReferenceEquals(main.ProceduralWeaponAnimation, pwa))
            return false;

        player = main;
        return true;
    }

    /// <summary>
    /// Re-reads the identities every frame; any change restarts the history. False when the effector objects are not
    /// (yet) all there, in which case the frame is vanilla.
    /// </summary>
    private static bool Track(IProceduralAnimationStrategy strategy, ProceduralWeaponAnimation pwa, Player player)
    {
        PlayerSpring hands = pwa.HandsContainer;
        if (hands == null)
            return false;

        Spring handsPositionNow = hands.HandsPosition;
        Spring handsRotationNow = hands.HandsRotation;
        Spring cameraRotationNow = hands.CameraRotation;
        Spring cameraPositionNow = hands.CameraPosition;
        BetterSpring swayNow = hands.SwaySpring;
        TurnAwayEffector turnAwayNow = pwa.TurnAway;
        if (handsPositionNow == null || handsRotationNow == null || cameraRotationNow == null || cameraPositionNow == null
            || swayNow == null || turnAwayNow == null)
            return false;

        // Any other recoil effect type (old recoil pipeline) leaves the recoil state alone: springs and TurnAway only.
        ShotEffector shooting = pwa.Shootingg;
        NewRecoilShotEffect? effect = shooting == null ? null : shooting.CurrentRecoilEffect as NewRecoilShotEffect;
        RecoilProcessBase? handPositionRecoilNow = null;
        RecoilProcessBase? handRotationRecoilNow = null;
        RecoilProcessBase? cameraRotationRecoilNow = null;
        WeaponRecoilValue[]? recoilValuesNow = null;
        if (effect != null)
        {
            handPositionRecoilNow = effect.HandPositionRecoil;
            handRotationRecoilNow = effect.HandRotationRecoil;
            cameraRotationRecoilNow = effect.CameraRotationRecoil;
            if (handPositionRecoilNow == null || handRotationRecoilNow == null || cameraRotationRecoilNow == null)
            {
                effect = null;
                handPositionRecoilNow = handRotationRecoilNow = cameraRotationRecoilNow = null;
            }
            else
            {
                WeaponRecoil weaponRecoil = effect.WeaponRecoil;
                recoilValuesNow = weaponRecoil == null ? null : weaponRecoil.Values;
            }
        }

        Player.AbstractHandsController controller = player.HandsController;
        float fixedStep = Time.fixedDeltaTime;

        bool identityChanged = !ReferenceEquals(pwa, _trackedPwa)
            || !ReferenceEquals(strategy, _trackedStrategy)
            || !ReferenceEquals(hands, _trackedHands)
            || !ReferenceEquals(effect, _trackedEffect)
            || !ReferenceEquals(recoilValuesNow, _trackedValues)
            || !ReferenceEquals(controller, _trackedController)
            || !ReferenceEquals(handsPositionNow, _handsPosition)
            || !ReferenceEquals(handsRotationNow, _handsRotation)
            || !ReferenceEquals(cameraRotationNow, _cameraRotation)
            || !ReferenceEquals(cameraPositionNow, _cameraPosition)
            || !ReferenceEquals(swayNow, _sway)
            || !ReferenceEquals(turnAwayNow, _turnAway)
            || !ReferenceEquals(handPositionRecoilNow, _handPositionRecoil)
            || !ReferenceEquals(handRotationRecoilNow, _handRotationRecoil)
            || !ReferenceEquals(cameraRotationRecoilNow, _cameraRotationRecoil);

        if (ViewmodelBlendMath.RestartsHistory(identityChanged, fixedStep, _trackedFixedStep))
        {
            _trackedPwa = pwa;
            _trackedStrategy = strategy;
            _trackedHands = hands;
            _trackedController = controller;
            _trackedEffect = effect;
            _trackedValues = recoilValuesNow;
            _handsPosition = handsPositionNow;
            _handsRotation = handsRotationNow;
            _cameraRotation = cameraRotationNow;
            _cameraPosition = cameraPositionNow;
            _sway = swayNow;
            _turnAway = turnAwayNow;
            _handPositionRecoil = handPositionRecoilNow;
            _handRotationRecoil = handRotationRecoilNow;
            _cameraRotationRecoil = cameraRotationRecoilNow;
            _trackedFixedStep = fixedStep;
            SizeValueArrays(recoilValuesNow == null ? 0 : recoilValuesNow.Length);
            _history = ViewmodelBlendMath.NoHistory;
        }

        if (_history == ViewmodelBlendMath.NoHistory)
            Seed();

        return true;
    }

    // Value arrays are reallocated only when the process count changes; a changed array reference with the same length
    // reuses them.
    private static void SizeValueArrays(int length)
    {
        if (_valuesCur.Length == length)
            return;

        _valuesPrev = new Vector3[length];
        _valuesCur = new Vector3[length];
        _valuesLiveBeforeSwap = new Vector3[length];
        _valuesBlended = new Vector3[length];
        _valuesNow = new Vector3[length];
    }

    // The pose before the first tick after a reset: prev == cur, so the first real tick blends from the fresh pair.
    private static void Seed()
    {
        ReadAll(_cur, _valuesCur);
        Array.Copy(_cur, _prev, SlotCount);
        Array.Copy(_valuesCur, _valuesPrev, _valuesCur.Length);
        _history = ViewmodelBlendMath.SeededHistory;
        _lastTickFixedTime = Time.fixedTime;
    }

    // Matches CameraPosition.FixedUpdate, the last statement of every tick: the whole swap set is final for this tick here.
    private static void SpringFixedUpdatePostfix(Spring __instance)
    {
        if (!ReferenceEquals(__instance, _tickSpring) || !RuntimeGate.GateSmoothViewmodelSway)
            return;

        try
        {
            (_prev, _cur) = (_cur, _prev);
            (_valuesPrev, _valuesCur) = (_valuesCur, _valuesPrev);
            ReadAll(_cur, _valuesCur);
            _history = ViewmodelBlendMath.AdvanceHistory(_history);
            _lastTickFixedTime = Time.fixedTime;
        }
        catch (Exception ex)
        {
            Fail(ex, nameof(SpringFixedUpdatePostfix));
        }
    }

    // Postfix after the tick loop, before ApplyTransformations / ApplyCameraTransformations.
    private static void ProcessEffectorsPostfix(ProceduralWeaponAnimation pwa, bool __runOriginal)
    {
        _tickSpring = null;
        if (!ReferenceEquals(pwa, _activePwa))
            return;

        _activePwa = null;
        if (!__runOriginal || !RuntimeGate.GateSmoothViewmodelSway || !ViewmodelBlendMath.CanBlend(_history))
            return;

        try
        {
            float alpha = ViewmodelBlendMath.BlendAlpha(Time.time, _lastTickFixedTime, Time.fixedDeltaTime);
            int slotCount = ActiveSlotCount();
            for (int i = 0; i < slotCount; i++)
                Now[i] = Lerp(_prev[i], _cur[i], alpha);
            for (int i = 0; i < _valuesCur.Length; i++)
                _valuesNow[i] = Lerp(_valuesPrev[i], _valuesCur[i], alpha);

            // LiveBeforeSwap snapshots the exact pre-swap simulation state (preserving between-frame writes like
            // BreathEffector.OnShot or ResetSpring on 0-tick frames). Blended is seeded from LiveBeforeSwap so a
            // throw partway through WriteBlended leaves unwritten slots restoring cleanly to LiveBeforeSwap.
            ReadAll(LiveBeforeSwap, _valuesLiveBeforeSwap);
            Array.Copy(LiveBeforeSwap, Blended, slotCount);
            Array.Copy(_valuesLiveBeforeSwap, _valuesBlended, _valuesLiveBeforeSwap.Length);
            _swapped = true;
            WriteBlended(Now, _valuesNow);
        }
        catch (Exception ex)
        {
            Fail(ex, nameof(ProcessEffectorsPostfix));
        }
    }

    // Never lets an exception inside ProcessEffectors strand _tickSpring or _activePwa across frames.
    private static Exception? ProcessEffectorsFinalizer(Exception? __exception)
    {
        if (__exception != null)
        {
            _tickSpring = null;
            _activePwa = null;
        }
        return __exception;
    }

    // Runs after the last Apply* of the frame (the left-stance / blindfire camera apply happens inside LateTransformations
    // itself). Independent of the gate: a swap must never outlive its frame.
    private static void LateTransformationsPostfix(ProceduralWeaponAnimation __instance)
    {
        if (!_swapped || !ReferenceEquals(__instance, _trackedPwa))
            return;

        try
        {
            RestoreSwapped();
        }
        catch (Exception ex)
        {
            Fail(ex, nameof(LateTransformationsPostfix));
        }
    }

    private static void TeleportPostfix(Player __instance)
    {
        if (_trackedPwa == null || !RuntimeGate.GateSmoothViewmodelSway)
            return;

        try
        {
            if (ReferenceEquals(__instance.ProceduralWeaponAnimation, _trackedPwa))
                _history = ViewmodelBlendMath.NoHistory;
        }
        catch (Exception ex)
        {
            Fail(ex, nameof(TeleportPostfix));
        }
    }

    // field = liveBeforeSwap + (fieldNow - blendedWritten): the exact pre-swap simulation state plus whatever
    // Apply* wrote to the field since the swap.
    private static void RestoreSwapped()
    {
        if (!_swapped)
            return;

        _swapped = false;
        ReadAll(Now, _valuesNow);
        int slotCount = ActiveSlotCount();
        for (int i = 0; i < slotCount; i++)
            SetSlot(i, Restore(LiveBeforeSwap[i], Now[i], Blended[i]));

        if (_trackedEffect == null)
            return;

        WeaponRecoilValue[] values = _trackedValues!;
        for (int i = 0; i < _valuesNow.Length; i++)
        {
            WeaponRecoilValue value = values[i];
            if (value == null || value.Process == null)
                continue;

            value.Process._current = Restore(_valuesLiveBeforeSwap[i], _valuesNow[i], _valuesBlended[i]);
        }
    }

    private static int ActiveSlotCount() => _trackedEffect == null ? BaseSlotCount : SlotCount;

    private static Vector3 Lerp(Vector3 a, Vector3 b, float t) =>
        new(ViewmodelBlendMath.Lerp(a.x, b.x, t), ViewmodelBlendMath.Lerp(a.y, b.y, t), ViewmodelBlendMath.Lerp(a.z, b.z, t));

    private static Vector3 Restore(Vector3 cur, Vector3 now, Vector3 blended) =>
        new(ViewmodelBlendMath.Restore(cur.x, now.x, blended.x), ViewmodelBlendMath.Restore(cur.y, now.y, blended.y), ViewmodelBlendMath.Restore(cur.z, now.z, blended.z));

    private static void ReadAll(Vector3[] slots, Vector3[] values)
    {
        int slotCount = ActiveSlotCount();
        for (int i = 0; i < slotCount; i++)
            slots[i] = GetSlot(i);

        if (_trackedEffect == null)
            return;

        WeaponRecoilValue[] recoilValues = _trackedValues!;
        for (int i = 0; i < values.Length; i++)
        {
            WeaponRecoilValue value = recoilValues[i];
            if (value == null || value.Process == null)
            {
                values[i] = Vector3.zero;
                continue;
            }

            values[i] = value.Process._current;
        }
    }

    // Writes the blended pose and records each value in Blended / _valuesBlended right after its field write.
    private static void WriteBlended(Vector3[] slots, Vector3[] values)
    {
        int slotCount = ActiveSlotCount();
        for (int i = 0; i < slotCount; i++)
        {
            SetSlot(i, slots[i]);
            Blended[i] = slots[i];
        }

        if (_trackedEffect == null)
            return;

        WeaponRecoilValue[] recoilValues = _trackedValues!;
        for (int i = 0; i < values.Length; i++)
        {
            WeaponRecoilValue value = recoilValues[i];
            if (value == null || value.Process == null)
                continue;

            value.Process._current = values[i];
            _valuesBlended[i] = values[i];
        }
    }

    // The recoil slots are only read while _trackedEffect is set, which guarantees the three recoil processes.
    private static Vector3 GetSlot(int slot)
    {
        switch (slot)
        {
            case HandsPositionSlot: return _handsPosition.Current;
            case HandsRotationSlot: return _handsRotation.Current;
            case CameraRotationSlot: return _cameraRotation.Current;
            case CameraPositionSlot: return _cameraPosition.Current;
            case SwaySlot: return _sway._pPos;
            case TurnPositionSlot: return _turnAway._position;
            case TurnRotationSlot: return _turnAway._rotation;
            case TurnCameraShiftSlot: return _turnAway._cameraShift;
            case TurnLElbowShiftSlot: return _turnAway._lElbowShift;
            case TurnRElbowShiftSlot: return _turnAway._rElbowShift;
            case RecoilHandPositionCurrentSlot: return _handPositionRecoil!.Current;
            case RecoilHandPositionOffsetSlot: return _handPositionRecoil!.Offset;
            case RecoilHandRotationCurrentSlot: return _handRotationRecoil!.Current;
            case RecoilHandRotationOffsetSlot: return _handRotationRecoil!.Offset;
            case RecoilCameraRotationCurrentSlot: return _cameraRotationRecoil!.Current;
            default: throw new ArgumentOutOfRangeException(nameof(slot));
        }
    }

    private static void SetSlot(int slot, Vector3 value)
    {
        switch (slot)
        {
            case HandsPositionSlot: _handsPosition.Current = value; break;
            case HandsRotationSlot: _handsRotation.Current = value; break;
            case CameraRotationSlot: _cameraRotation.Current = value; break;
            case CameraPositionSlot: _cameraPosition.Current = value; break;
            case SwaySlot: _sway._pPos = value; break;
            case TurnPositionSlot: _turnAway._position = value; break;
            case TurnRotationSlot: _turnAway._rotation = value; break;
            case TurnCameraShiftSlot: _turnAway._cameraShift = value; break;
            case TurnLElbowShiftSlot: _turnAway._lElbowShift = value; break;
            case TurnRElbowShiftSlot: _turnAway._rElbowShift = value; break;
            case RecoilHandPositionCurrentSlot: _handPositionRecoil!.Current = value; break;
            case RecoilHandPositionOffsetSlot: _handPositionRecoil!.Offset = value; break;
            case RecoilHandRotationCurrentSlot: _handRotationRecoil!.Current = value; break;
            case RecoilHandRotationOffsetSlot: _handRotationRecoil!.Offset = value; break;
            case RecoilCameraRotationCurrentSlot: _cameraRotationRecoil!.Current = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(slot));
        }
    }
}
