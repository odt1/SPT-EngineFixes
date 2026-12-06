using System;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.InputSystem;
using EFT.Vaulting;
using EFT.Vaulting.Models;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Fixes four vanilla vaulting raycast and input waste bugs:
/// 1. MoveInputTranslator routes both Vaulting and VaultingEnd to the same toggle, trapping
///    TryVaulting() running every frame after UI/Alt-Tab cancels a hold.
/// 2. MovementContext.AutoVaultingSettingEnabled leaks the local player's Automatic vaulting
///    setting onto non-local / observed player controllers.
/// 3. VaultingComponent.DoVaultingTick fires ~30-65 Physics.Raycasts per frame for non-local
///    players and while the local player is idle, airborne, prone, or out of stamina.
/// 4. ObstacleCalculatorModel.CalculateMainObstacle runs ~41 flat-ground raycasts when
///    MaxWeightPoint.Collider is null and redundantly repeats CalculateOverObstacleRatio inside
///    both plateau loops.
///
/// Single-owner coexistence: when BetterClimbing (com.odt.betterclimbing) is installed it owns
/// these exact patches, and EngineFixes yields cleanly without attaching any Harmony hooks.
/// </summary>
internal static class VaultingPerfOpt
{
    public const string BetterClimbingGuid = "com.odt.betterclimbing";

    private static readonly AccessTools.FieldRef<MovementContext, Player> MovementPlayer =
        AccessTools.FieldRefAccess<MovementContext, Player>("_player");

    private static bool _initialized;
    private static bool _betterClimbingInstalled;
    private static float _nextAutoScanAt;

    public static bool BetterClimbingInstalled => _betterClimbingInstalled;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _nextAutoScanAt = 0f;

        _betterClimbingInstalled = Chainloader.PluginInfos.ContainsKey(BetterClimbingGuid);
        if (_betterClimbingInstalled)
        {
            RuntimeGate.MarkUnavailable(
                Settings.FixVaultingRaycasts,
                "disabled: BetterClimbing is installed");
            return;
        }

        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(MoveInputTranslator), nameof(MoveInputTranslator.TranslateCommand)),
                nameof(TranslateCommandPrefix));

            PatchPrefix(
                harmony,
                AccessTools.PropertyGetter(typeof(MovementContext), nameof(MovementContext.AutoVaultingSettingEnabled)),
                nameof(AutoVaultingSettingEnabledPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(VaultingComponent), nameof(VaultingComponent.DoVaultingTick)),
                nameof(DoVaultingTickPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(ObstacleCalculatorModel), nameof(ObstacleCalculatorModel.CalculateMainObstacle)),
                nameof(CalculateMainObstaclePrefix));

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo("[VaultingPerfOpt] Installed 4 vaulting raycast/input fixes.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(VaultingPerfOpt));
        }
    }

    public static void OnRaidStart()
    {
        _nextAutoScanAt = 0f;
    }

    public static void OnRaidEnd()
    {
        _nextAutoScanAt = 0f;
    }

    public static void OnApplicationFocus(bool hasFocus)
    {
        if (hasFocus
            || _betterClimbingInstalled
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FixVaultingRaycasts))
        {
            return;
        }

        try
        {
            GameWorld? world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            Player? player = world?.MainPlayer;
            if (player != null && player.IsVaultingPressed)
                player.DisableVaulting();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(OnApplicationFocus));
        }
    }

    public static void Shutdown()
    {
        _nextAutoScanAt = 0f;
        _betterClimbingInstalled = false;
        _initialized = false;
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(VaultingPerfOpt), prefixName)
            ?? throw new MissingMethodException(typeof(VaultingPerfOpt).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }

    private static bool TranslateCommandPrefix(
        MoveInputTranslator __instance,
        ECommand command,
        ref InputNode.ETranslateResult __result)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FixVaultingRaycasts)
            || __instance._controller == null)
        {
            return true;
        }

        try
        {
            if (command == ECommand.Vaulting)
            {
                if (!__instance._controller.IsVaultingPressed)
                    __instance._controller.EnableVaulting();
                __result = InputNode.ETranslateResult.Ignore;
                return false;
            }

            if (command == ECommand.VaultingEnd)
            {
                if (__instance._controller.IsVaultingPressed)
                    __instance._controller.DisableVaulting();
                __result = InputNode.ETranslateResult.Ignore;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(TranslateCommandPrefix));
        }

        return true;
    }

    private static bool AutoVaultingSettingEnabledPrefix(MovementContext __instance, ref bool __result)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FixVaultingRaycasts))
            return true;

        try
        {
            Player? player = MovementPlayer(__instance);
            if (player != null && player.IsYourPlayer)
                return true;

            __instance._isAutoVaultingEnabled = false;
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(AutoVaultingSettingEnabledPrefix));
            return true;
        }
    }

    private static bool DoVaultingTickPrefix(VaultingComponent __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FixVaultingRaycasts))
            return true;

        try
        {
            MovementContext? mc = __instance._vaultingContext as MovementContext;
            Player? player = mc != null ? MovementPlayer(mc) : null;
            if (player == null || !player.IsYourPlayer)
                return false;

            if (!__instance._vaultingSettings.IsActive
                || __instance.IsVaulting()
                || !__instance._isAutoVaultingSettingEnable())
            {
                return false;
            }

            IVaultingContext ctx = __instance._vaultingContext;
            // Keep strict < 0f: IdlePlayerState.Move initializes MovementDirection = direction * 0.01f.
            if (!ctx.IsGrounded || ctx.MovementDirection.y < 0f)
                return false;
            if (!player.IsForwardInputDirection)
                return false;
            if (mc!.PoseToInt == 0 || mc.BlindFire != 0 || mc.IsInPronePose)
                return false;
            if (!__instance._canVaultByStaminaGetter() && !__instance._canClimbByStaminaGetter())
                return false;

            float now = Time.time;
            int hz = Mathf.Clamp(Settings.AutoVaultScanHz.Value, 10, 120);
            if (now < _nextAutoScanAt)
                return false;

            _nextAutoScanAt = now + 1f / hz;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(DoVaultingTickPrefix));
            return true;
        }
    }

    private static bool CalculateMainObstaclePrefix(
        ObstacleCalculatorModel __instance,
        ref GridSurfaceCalculatorDataTransferModel data)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FixVaultingRaycasts))
            return true;

        try
        {
            if (data.MaxWeightPoint.Collider == null)
            {
                __instance.Clear();
                __instance.TargetCollider = null;
                return false;
            }

            __instance.TargetCollider = data.MaxWeightPoint.Collider;
            Vector3 p = data.MaxWeightPoint.LocalPoint;
            __instance.CalculateMinOverObstacleHeight(data.MaxWeightPoint.WorldPoint);

            int maxIdx = data.MaxWeightPoint.Index;
            int count = data.VerticalHitPoints.Count;
            bool validIndex = maxIdx >= 0 && maxIdx < count;

            bool hasLastRatioPoint = false;
            Vector3 lastRatioPoint = default;

            if (validIndex)
            {
                for (int i = maxIdx + 1; i < count; i++)
                {
                    Vector3 p2 = data.VerticalHitPoints[i].LocalPoint;
                    if (!(Mathf.Abs(p2.y - p.y) <= __instance._maxHeightOffset))
                        break;

                    __instance._mainObstacleLength = __instance.CalculateLength(ref p2, ref p);
                    __instance._mainObstacleHeight = __instance.CalculateHeight(ref p2, ref p);
                    __instance._distanceToMainObstacle = __instance.CalculateDistance(ref p);
                    __instance.CalculateMinOverObstacleHeight(data.VerticalHitPoints[i].WorldPoint);
                    lastRatioPoint = p2;
                    hasLastRatioPoint = true;
                }
            }

            float backwardLength = 0f;
            if (validIndex)
            {
                for (int j = maxIdx - 1; j > -1; j--)
                {
                    Vector3 p3 = data.VerticalHitPoints[j].LocalPoint;
                    if (!(Mathf.Abs(p3.y - p.y) <= __instance._maxHeightOffset))
                        break;

                    backwardLength = __instance.CalculateLength(ref p3, ref p);
                    __instance._mainObstacleHeight = __instance.CalculateHeight(ref p3, ref p);
                    __instance._distanceToMainObstacle = __instance.CalculateDistance(ref p);
                    __instance.CalculateMinOverObstacleHeight(data.VerticalHitPoints[j].WorldPoint);
                    lastRatioPoint = p3;
                    hasLastRatioPoint = true;
                }
            }

            __instance._mainObstacleLength += backwardLength;
            if (__instance._mainObstacleLength == 0f)
            {
                Vector3 p4 = p + new Vector3(0f, 0f, data.GridSteppingZ);
                __instance._mainObstacleLength = __instance.CalculateLength(ref p4, ref p);
                __instance._mainObstacleHeight = __instance.CalculateHeight(ref p4, ref p);
                __instance._distanceToMainObstacle = __instance.CalculateDistance(ref p);
                lastRatioPoint = p4;
                hasLastRatioPoint = true;
            }

            if (hasLastRatioPoint)
                __instance.CalculateOverObstacleRatio(lastRatioPoint);

            Collider? hitCol = validIndex ? data.VerticalHitPoints[maxIdx].Collider : null;
            __instance._isTerrain =
                hitCol != null && hitCol.gameObject.layer == (int)LayersMaskController.TerrainLayer;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixVaultingRaycasts, ex, nameof(CalculateMainObstaclePrefix));
            return true;
        }
    }
}
