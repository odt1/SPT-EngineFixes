## Technical Verification

### Why render FPS drives AI logic

In SPT `4.1.6` (`0.16.9.40743`), `EFT.ClientApplication.PlayerUpdateQueue` returns `EUpdateQueue.Update` (`EFT/ClientApplication.cs:32`). Both `BaseLocalGame.Update()` -> `BotsController.UpdateByUnity()` -> `BotOwner.UpdateManual()` and `GameWorldUnityTickListener.Update()` -> `GameWorld.DoWorldTick()` -> `SAIN` `WorldTickPatch` execute **once per rendered frame**. Because `GetPlayer.UpdateQueue == EUpdateQueue.Update`, `BotOwner.UpdateManual()` also runs `Mover.ManualFixedUpdate()` and `Steering.ManualFixedUpdate()` every render frame (not inside Unity's `FixedUpdate`). Unity's `Time.fixedDeltaTime` stays constant at `1f / 60f` (`0.016667 s`).

### FPS Scaling Summary Table

| Bug / Subsystem | Owner | Root Formula | @ 40 FPS | @ 60 FPS | @ 120 FPS | @ 144 FPS |
|---|---|---|---|---|---|---|
| Moving Scav aim/spread penalty (`_lastFrameMove`) | Base game + `SAIN` | `speed * Time.deltaTime > 0.01` (`WalkSpeed` `0.625-0.717`; Scav strafe `0.50-0.65`) | **Active** (`1.5x` aim time, `1.5x-1.7x` spread) | **Lost on strafe** (active only for full walk) | **100% GONE** (moving Scavs get stationary accuracy) | **100% GONE** |
| Bot aim steering 90% angular closure (`Aiming`, `f=0.10`) | `SAIN 4.5.1` | `Quaternion.Slerp(..., 0.10)` per frame (`deltaTime` ignored) | `546 ms` | `364 ms` | **`182 ms` (3.0x faster)** | **`152 ms` (3.6x faster)** |
| 90 deg turn into fire cone (`dot >= 0.85`) | `SAIN 4.5.1` | Same (`9.874 / FPS`) | `247 ms` | `165 ms` | **`82 ms` (3.0x faster)** | **`69 ms` (3.6x faster)** |
| Moving-target tracking residual error after 250 ms | `SAIN 4.5.1` | `0.9^(0.25 * FPS)` | `34.9%` | `20.6%` | **`4.2%` (8.2x tighter)** | **`2.25%` (15.5x tighter)** |
| Bot recoil half-life (`BOT_RECOIL_DECAY_COEF = 0.3`) | `SAIN 4.5.1` (unpatched for Scavs in `COMET`) | `0.995^(FPS * t)` (`Time.fixedDeltaTime` used per render frame) | `3.46 s` | `2.30 s` | **`1.15 s` (3.0x faster)** | **`0.96 s` (3.6x faster)** |
| Negative-sign recoil instant-zero delay (25% of shots) | `SAIN 4.5.1` | Missing `Mathf.Abs` on `Recoil.cs:59` (zeros in 1 frame) | `25.0 ms` | `16.7 ms` | **`8.3 ms`** | **`6.9 ms`** |
| Crouch / lean transition speed | Base game + `SAIN 4.5.1` | Constant `0.2f`/frame (vanilla) or `Time.fixedDeltaTime`/frame (`SAIN`) | `0.67x` | `1.0x` | **`2.0x` (3x vs 40 FPS)** | **`2.4x` (3.6x vs 40 FPS)** |
| Body-part LoS raycast sweep (`EnemyVisionJob`) | `SAIN 4.5.1` | `yield return null` + `WaitForSeconds(1/30)` | `13.3 Hz` (`3.3` rays / `0.25 s`) | `20.0 Hz` (`5.0` rays / `0.25 s`) | **`24.0 Hz` (`6.0` rays / `0.25 s`, 1.8x)** | **`24.0 Hz`** |
| Tactical maneuver probe throughput (`DoorWorkBudget`) | `COMET 1.3.0` (PMCs/PScavs only) | `2` ops / `0.5 ms` per `Time.frameCount` | `80 ops/s` | `120 ops/s` | **`240 ops/s` (3.0x)** | **`288 ops/s`** |

### Detailed Code References

#### 1. Base game: `BotAimingData.Move` moving-penalty cliff
- **Files:** `BotAimingData.cs:353-358`, `UnderbarrelLauncherBotAiming.cs:352-357`, `BotMover.cs:906,932`, `SAIN/Classes/Player/PlayerMovementController.cs:233`, `SPT_Data/database/globals.json:37133-37137`, `SPT_Data/database/bots/types/assault.json`.
- **Code:**
  ```csharp
  public void Move(float speed = 0f)
  {
      float a = speed * Time.deltaTime;
      _lastFrameMoveDelta = Mathf.Lerp(a, _lastFrameMoveDelta, 0.1f);
      _lastFrameMove = _lastFrameMoveDelta > AimingSettings.BOT_MOVE_IF_DELTA;
  }
  ```
- **Why only Scavs (and a few Scav-like roles) hit the cliff:** 44 of 228 `(botType, difficulty)` configs in `SPT_Data` set `BOT_MOVE_IF_DELTA = 0.01` (`assault`, `cursedassault`, `crazyassaultevent`, `marksman`, `bossboarsniper`, `shooterbtr`, infected types, `peacemaker`/`skier`). The other 184 (PMCs, raiders, rogues, bosses) set `3.01`, so `_lastFrameMove` was already permanently `false` at all framerates.
- **Downstream penalties skipped once `_lastFrameMove` becomes `false`:**
  - `BotAimingData.CalcTimeShoot` (`BotAimingData.cs:497-500`): skips `TIME_COEF_IF_MOVE` (`1.5x` on `assault` easy/normal/hard).
  - `SAIN` `AimTimePatch` (`SAIN/Patches/Shoot/AimDataPatches.cs:214,251,306-319`): skips `COEF_IF_MOVE` (`1.5x`).
  - `BotAimingData.CalcTargetOffset` (`BotAimingData.cs:561-564`): skips `COEF_IF_MOVE` (`1.7x` easy, `1.6x` normal, `1.5x` hard on `assault`).

#### 2. `SAIN 4.5.1`: Un-normalized steering, per-frame `fixedDeltaTime` recoil/pose/lean, and head-hit rules
- **Steering (`SAIN/Types/predictivesmooth.cs:95-132`, called from `AimDataPatches.cs:388-424`):** `CalculateAdaptiveSmoothingFactor` accepts `deltaTime`, ignores it (the 60 FPS normalization line on line 123 is commented out), and returns raw `config.SmoothingFactor * convergenceMultiplier` directly to `Quaternion.Slerp` every render frame.
- **Recoil (`SAIN/Classes/Bot/WeaponFunction/Recoil.cs:52-66`):** `CalcRecoilDecay()` runs every render frame via `WorldTickPatch` -> `SAINBotInfoClass.ManualUpdate` -> `BotWeaponInfoClass.ManualUpdate`, multiplying by `Time.fixedDeltaTime * _recoilDecayCoef`. Line 59 checks `_currentRecoilHorizAngle <= 0.001f && _currentRecoilVertAngle < 0.001f` without `Mathf.Abs`, instantly zeroing negative-sign rolls on the next frame.
- **Pose and lean (`SAIN/Classes/Bot/Mover/PoseClass.cs:24-32`, `LeanClass.cs:49,60`):** Both pass `Time.fixedDeltaTime` into `SmoothDampenedFloat.Get` every render frame via `SAINMoverClass.ManualUpdate`. (Vanilla `BotMover.cs:963-974` also steps crouch/stand pose by constant `0.2f` per render frame without `deltaTime`.)
- **Raycast sweep (`SAIN/Classes/BotManager/Jobs/VisionRaycastJob.cs:35-73`):** `EnemyVisionJob` yields `null` (1 frame) after `ScheduleBatch` and then `WaitForSeconds(1f / 30f)`, shifting effective sweep cadence from `13.3 Hz` @ 40 FPS to `24.0 Hz` @ 120+ FPS inside `EnemyPartDataClass`'s `0.25 s` `SUCCESS_PERIOD` hold window.
- **Headshot path (`SAIN/Patches/Fixes/RemoveSkillIssueController.cs:14-26`, `AimDataPatches.cs:161-196`, `EnemyAimTarget.cs:38-169`):** `RemoveSkillIssueController` transpiles `BotOwner.ShouldApplyDamage` to always return `true` (removing vanilla's `MISS_TO_HEAD` and `MISS_ON_MOVE` protection), `AimOffsetPatch` drops `_offsetBadShoots`, and `SAIN 4.5.1` targets upper-chest colliders (`SpineTop`, `RibcageUp`, `RightSideChestUp`, `LeftSideChestUp`) without the pre-4.5 `CheckYValue` downward clamp.
- **No FPS-driven AI limiter:** `SAINAILimit` (`SAINAILimit.cs:27-71`) is strictly distance-based and disabled whenever a bot has an active human enemy.

#### 3. `COMET 1.3.0`: Confirms the `SAIN` timing bugs, but excludes Scavs
- **`COMET/Client/NativeTimingAdapter.cs:24-151`:** Explicitly patches `SAIN`'s `Recoil.CalcRecoilDecay`, `PoseClass.ManualUpdate`, and `LeanClass.SetTilt` to use real elapsed wall time (`Math.Pow(retention, elapsed / step)` and `SmoothingElapsed`).
- **Scope gap:** Both fixes check `NativeFixScope(bot)` (`COMET/Client/LiquidwarpFixesAdapter.cs:66-75`) -> `NativeAdapter.IsSupportedAi(bot)` -> `BotEligibility.Supports` (`COMET/Client/BotEligibility.cs:10-49`), which only matches `pmcUSEC`, `pmcBEAR`, and AI Player Scavs. Ordinary Scavs (`WildSpawnType.assault`), sniper Scavs, bosses, guards, rogues, and raiders bypass the fix.
- **Headshots / aiming:** `COMET`'s `OpeningShotAdapter` (which pulls aim toward `EBodyPart.Head`) returns immediately if `!enemy.IsAI` (`OpeningShotAdapter.cs:48,125,141`) and never targets human players. `RecoilRecoveryAdapter` is OFF by default and FPS-independent.
- **Per-frame planning budgets:** Shared `DoorWorkBudget` (`Shared/DoorApproach.cs:485,521`, 2 ops / 0.5 ms per frame) and 1-candidate/frame probes (`CrossfireExecution`, `CornerPeekAdapter`, `CombatStepAdapter`) finish faster at higher FPS, making PMCs/PScavs start tactical maneuvers sooner without altering aim or spread.

#### 4. `ORBIT 3.5.0`: No combat FPS coupling
- `OrbitBrainLayer` runs at BigBrain priority 19 (strictly below `SAIN : Combat Layer` priority 20) and releases control before combat starts.
- Zero hooks on aiming, shooting, recoil, scatter, or headshots. `SniperContactRangePatch` only applies when `Target.AIData.IsAI == true`. Awake bots are unthrottled; all movement and wake timers use `Time.deltaTime` / `Time.time` / stopwatch ms.

#### 5. Systems Verified FPS-Independent (Ruled Out)
- **Weapon fire rate / RPM:** `AutomaticFireOperation.Update` (`EFT/Player.cs:2722-2775`) and `SingleFireOperation.Update` (`EFT/Player.cs:4498-4505`) properly accumulate `deltaTime` with multi-shot sub-stepping.
- **Bullet ballistics:** `BallisticsCalculator.ManualUpdate(dt)` and `Shot.Tick(dt)` interpolate precomputed `0.01 s` trajectory tables.
- **Vanilla vision & `SAIN` sight-gain speed:** `AITaskManager` schedules `LookSensor` on a real-time period (`0.1 s-0.6 s`, only ~12 ms average quantization difference between 30 and 120 FPS), and `EnemyPartVision.UpdateVisibilityLevel` integrates linearly with `deltaTime`. `SAIN`'s `UpdateEFTVision` + `Enemy.ShallCheckLook` does not speed up sight gain at high FPS.
- **Vanilla aim curve & vanilla recoil:** `BotAimingData.NodeUpdate` (`_curBetterAimTime += Time.deltaTime`) and `RecoilData.LosingRecoil` (`_remainRecoilTime -= Time.deltaTime`) are framerate-independent.
- **Stutter aim-reset edge case:** Heavy >100 ms stutters while sprinting can trip `BotAimingData.CheckDistAndRecalc` (`RECALC_DIST = 0.7 m`), resetting bot aim lock; smoother frame pacing avoids those accidental resets, though steady 30-200 FPS never trips it.

#### 6. `EngineFixes 0.30.0` Verification Matrix

| Subsystem | What It Changes | Bot AI / Combat Impact |
|---|---|---|
| `PhysicsFixes` (`FinerPhysicsBroadphase`, `SkipUnusedHitTriggers`, opt-in `CapRaidPhysics60Hz`) | 16x16 PhysX MBP grid; ignores unused `HitCollider(16)`-vs-`Triggers(13)` contact matrix (auto-disabled if any mod listens to triggers); opt-in 60 Hz `Physics.Simulate` (OFF by default) | **None.** Raycasts/linecasts ignore the collision matrix; `Time.fixedDeltaTime` and `Physics.SyncTransforms()` are untouched. |
| `CombatPhysicsOpt` | Skips `ColliderExtrusion` on disabled colliders; culls decorative shell bounces >25 m; throttles distant `LaserBeam` meshes; throttles distant flat-ground BTR snap | **None.** Hitboxes, ballistics, and AI light/laser detection (`IAIData.UsingLight`, `FlashlightRaycastJob`) are untouched. |
| `PhysicsGateOpt` | Unregisters parked/driving BTR suspension rigidbody (spline pose, turret AI, and hit detection untouched); holds idle tripwire rigidbodies out of `Physics.Simulate` with swept player/bot walk-in checks calling vanilla `BaseTripwire.CollisionEnter`; keeps `SyncTransforms()` running after local corpse loot | **None on bot AI, aim, hitboxes, or vision.** (Animated non-player objects like doors do not trip an idle wire unless `Physics.Simulate` is already running; players, bots, grenades, loot, and ragdolls still trigger normally.) |
| `ViewmodelInterpolation` | Blends 50 Hz procedural sway/recoil/turn-away display slots between fixed ticks and restores exact simulated state afterward; strictly gated to `GameWorld.MainPlayer` in `FirstPerson` | **None on bots or hitboxes.** Bots and observed players are never touched (adds up to ~20 ms smoothing latency to the local player's own first-person weapon pose only). |
| `StaticLodCuller` / `ShadowCasterCuller` / `CullingManagerOpt` / `LightSystemsOpt` | Native `forcedLODMask = 0x80` on static distant/off-screen `LODGroup`s; disables out-of-range `ShadowsOnly` renderers; parity dirty-slot `CullingManager` & 20-bucket lights | **None.** Zero colliders disabled; `CullingLightObject` / `LightProbes` stay intact for `COMET` `SceneExposure`. |
| `RaidFixes` / `FrameAllocOpt` / `UnityLoopPatches` | Off-camera `AmbientLight` skip, leak cleanup, idle screen FX skip; static delegates in `GameWorld.PlayerTick`; native SIMD visibility & stationary `NavMeshObstacle` skip | **None.** Exact behavioral parity; dynamic `NavMeshObstacle` carving flags (`+0xA4`) are preserved for `COMET` and `ORBIT`. |
| `BotSpawnOpt` / `JobBudgetOpt` / `AudioLoadingOpt` | Reuses discovered `BotZone[]`, trims initial `BotProfileClient.LoadBots` 500 ms delay during raid load, caches absent `DebugBotData.txt` as vanilla `null`; caps repeat `JobScheduler.ExecuteContinuations` re-spins; async FMOD clip decode + weapon clip preload | **None.** Zero changes to mid-raid bot waves, stats, or hostility; `SAIN`, `ORBIT`, `COMET`, and vanilla bot combat loops never use `JobScheduler`; bot hearing uses programmatic sound events (`BotEventHandler` / `OnShoot`), never `AudioSource` decode state. |
| `AssetPoolFixes` / `LoadingFixes` / `SceneLoadOpt` / `MipStreamingFix` / `StreamableBundles` / `JitPrewarmOpt` | Asset-pool leak & raid-exit cleanup, map-load priority/frame-cap leases, bounded scene activation, texture streaming/decal/icon fixes, and menu-only JIT script prewarming | **None.** Zero in-raid AI, hitbox, vision, or ballistics changes (`JitPrewarmOpt` pauses during raids and only reduces mid-raid JIT stutters). |

### Upstream Fix Checklist (For Mod Authors)

1. **Base game (`BotAimingData.Move`):** Compare movement speed directly (or scale by a fixed `1/60` reference step instead of variable `Time.deltaTime`) so `BOT_MOVE_IF_DELTA = 0.01` does not silently disable moving penalties above 50-72 FPS.
2. **`SAIN`:**
   - Replace raw per-frame `adaptiveFactor` in `predictivesmooth.cs:121-123` with framerate-independent exponential smoothing (`1f - Mathf.Pow(1f - adaptiveFactor, deltaTime * 60f)`).
   - Replace `Time.fixedDeltaTime` with actual frame `deltaTime` (or exponential real-time decay) in `Recoil.cs:56`, `PoseClass.cs:24`, and `LeanClass.cs:49,60`, and add `Mathf.Abs` to the zero-clamp check on `Recoil.cs:59`.
   - Fix `BotAimingData.Move` via patch if desired so Scav moving penalties work consistently at 60-240+ FPS.
3. **`COMET`:** Widen `NativeTimingAdapter` from `IsSupportedAi` to `RoleDisabled` (`BotEligibility.cs:42-49`) so ordinary Scavs, snipers, bosses, rogues, and raiders also receive its existing `SAIN` recoil/pose/lean timing fixes.
