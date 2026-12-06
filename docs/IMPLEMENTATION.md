# SPT-EngineFixes - Technical Implementation, Fix Ledger & Benchmarks

This document is the under-the-hood companion to [README.md](../README.md). Every optimization listed below was built clean-room from decompiled `Assembly-CSharp` (`0.16.9.40743`), `UnityPlayer.dll` / `mono-2.0-bdwgc.dll` PDB disassembly, and live QPC-synchronized ETW + PresentMon + Mono allocation profiling via [SPT-Telemetry](https://github.com/odt1/SPT-Telemetry).

---

## 1. Architecture & Zero-Trust Safety Invariants

Patching a live multi-threaded Unity + Mono game engine without causing mystery crashes 40 minutes into a raid requires strict guardrails. EngineFixes enforces seven non-negotiable invariants:

1. **In-Memory PE RSDS Build Verification (`Client/Core/BuildVerifier.cs`)**: Reads the PE `IMAGE_DEBUG_DIRECTORY` (`RSDS` CodeView record) straight from the already-mapped `UnityPlayer.dll` and `mono-2.0-bdwgc.dll` module bases via `GetModuleHandleW` (zero disk reads, zero 37 MB LOH spikes). Native patches refuse to touch a single byte unless exact PDB GUID + Age match (`UnityPlayer.dll` `BD9605D7A8BC4F21AF766D4707334ADC1`, `mono-2.0-bdwgc.dll` `84118EDF9E7A43D6B39AAD583715AA2F1`) **and** every target site matches its exact expected prologue bytes.
2. **Stop-the-World Atomic Code Patching (`Native/patchmem.c` -> `EngineFixesNative.dll`)**: Every single native patch and restore (37 patch sites across Mono and UnityPlayer, zero exceptions) goes through `EngineFixesPatchBytesSafe`: bracketed on the managed side (`NativeBridge.PatchBytesSafe`) by `mono_unity_gc_disable`/`mono_unity_gc_enable` to eliminate mutual-suspension deadlocks with Mono Boehm `GC_stop_world()`, serialized across concurrent callers via an atomic lock-free spin flag (`g_patch_lock`), using a zero-heap `NtGetNextThread` fixpoint suspend loop (failing closed on unreadable thread IDs, verifying exit status with `WaitForSingleObject` instead of `STILL_ACTIVE`, and falling back to pre-suspend-only `TH32CS_SNAPTHREAD` only if the initial `NtGetNextThread` syscall is unsupported, so the Windows process heap lock is never touched while sibling threads are suspended), 16-byte-aligned `CONTEXT.Rip` safety checking, `FlushInstructionCache`, and MSYS2 UCRT64 compilation (verified at build time to define `_UCRT` and import `KERNEL32.dll` + UCRT api-sets only, zero `msvcrt.dll`). Stress-tested offline across 250 single-patcher cycles plus concurrent multi-patcher + thread-churn contention with `0` torn instructions.
3. **Zero Hand-Assembled Machine Code (`tools/asm/`)**: Every x86-64 code cave and inline patch is assembled from GAS `.s` source via `as --64`, bounded by `*_end` symbols, validated byte-for-byte against the C# byte arrays and runtime binaries, and executed inside a native C behavioral/ABI/SIMD harness (`18/18` passing). AVX2 paths are gated on CPUID + `xgetbv(0)` OSXSAVE with SSE2 fallbacks.
4. **Thread-Safe Gating & Failure Isolation (`Client/Core/RuntimeGate.cs`)**: Hot worker-thread patches read dedicated `volatile bool` gates synced on the main thread. Any unexpected runtime failure records atomically in a lock-free `ConcurrentDictionary`, flips its gate off immediately, logs the exception, and defers teardown/notification to the main thread. Hideout scenes (`HideoutGameWorld` / `NarrateGameWorld`) are latched at `GameWorld.Awake()` so raid-only systems stay dormant in Hideout.
5. **Mono `gshared` & Unity Fake-Null Discipline**: Never Harmony-patches two closed reference-type instantiations of the same generic class (`ComponentSystem<T, TS>` is driven externally; the sole generic patch `BaseHandbook<HandbookNode>.IsChildOf` takes `object? __instance`). Never retains Unity `Object`/`Camera`/`Renderer`/`LODGroup`/`Player` references in static collections across raids (preventing Mono's post-raid `Resources.UnloadUnusedAssets` liveness crash), and never stores self-capturing closures inside `ConditionalWeakTable` values (Mono Boehm ephemeron cycle rule).
6. **Symmetrical Teardown & Live A/B Support (`Plugin.OnDestroy` + `Disable all fixes`)**: Every raid system resets cleanly on raid exit, and toggling `Disable all fixes (A/B test)` (or unloading) restores all 37 native patch sites, `JobsUtility.JobWorkerCount`, `GarbageCollector.GCMode`, `Camera.opaqueSortMode`, `Physics.IgnoreLayerCollision`, `Camera.onPreCull` handlers, `AppDomain.AssemblyLoad`, volumetric optic RTs, MipStreaming settings/camera biases/texture pins, and live single-bridge event owners. Executable caves stay mapped safely while Unity job worker threads remain alive.
7. **Zero Silent Mod Conflicts**: Aborts cleanly with zero patches if `Smoothie` is present; auto-yields vaulting to `BetterClimbing`; scans loaded assemblies (and deferred main-thread `AssemblyLoad` events with a raid-start retry for transient load failures) via `PhysicsTriggerPolicy` for third-party `MonoBehaviour` types declaring Unity `OnTriggerEnter`/`OnTriggerStay`/`OnTriggerExit` callbacks (including abstract bases, closed generic bases, and overloaded methods, without false-positiving on vanilla `TriggerWithId` subclasses such as `WTT-ClientCommonLib`'s `SalvageItemTrigger`/`ZoneFlareTrigger` or explicit `IPhysicsTrigger` implementations) and auto-yields `SkipUnusedHitTriggers` if found (e.g. `tarkin.doordash.PlayerDamager`). Exposes `NativePatchEngine.GetActiveCaves()` so `ODT-Telemetry` symbolizes every `NativeCave!EngineFixes:*` frame in ETW profiles automatically.

---

## 2. Complete Fix Ledger

### 2.1 Native Runtime Patches (`Client/NativePatches/`)

**37 byte-patch sites** backed by **19 executable code caves**, all toggleable live via F12:

| Module | Binary & Scope | What the Engine Was Doing -> What EngineFixes Does |
|---|---|---|
| **`MonoRuntimePatches`** | `mono-2.0-bdwgc.dll` (6 sites: 2 write barriers + 4 coop-GC stubs) | `GC_dirty_inner` executed an unconditional atomic `lock cmpxchg` on GC card pages that were already dirty; `mono_gc_wbarrier_set_field` did dead cooperative-GC TLS lookups and NULL-store work before calling it; four cooperative-GC safe-region stubs burned cycles on every managed/native hop despite Unity running preemptive suspend. Added read-before-CAS dirty checks, an inline leaf write-barrier fast path checking the BDWGC dirty bitmap before tail-calling `GC_dirty_inner`, and leaf early returns for the 4 dead coop-GC stubs. |
| **`UnityLoopPatches`** | `UnityPlayer.dll` (7 sites) | **1. `VisibilityScan` (`0x3EE942`)**: 16-byte SSE2 / 32-byte AVX2 SIMD scan over renderer visibility flags (realloc-safe). **2. `NavObsLoop` (`0xA47740`)**: hoists the active `NavMeshAgent` check once per call and runs a tight 1-cache-line `prefetcht0` fast-skip loop over clean stationary obstacles (`m_DirtyFlags == 0 && m_CarvingState == 0 && crowdHandle == 0`), breaking out with exact vanilla state for dirty/moving obstacles (preserving `NavMeshCarving`) and jumping to `0xA47945` (`CrowdManager::RemoveObstacle`) to clear stale crowd handles. **3. `NavVelocity` (`0xA47831`) & 4. `NavCrowd` (`0xA4791A`)**: skip unused Rigidbody velocity queries and remove stale `CrowdManager` handles via `0xA47945` when 0 active agents exist (fixing the post-toggle `GetWorldExtents`/`GetWorldCenterAndAxes` leak). **5. `LightCount` (`0x3FC771`)**: O(1) read of `[LightManager+0x1C]`. **6. `IsStateMachineBehaviour`**: lockless `weak_ptr` check. **7. `NotifyInvisible`**: AVX2 32 B / SSE2 16 B scan skipping memory writes on all-zero blocks. |
| **`UnityLodLoopV2Patch`** | `UnityPlayer.dll` (`0x4FC7C0`, 1 site) | Replaces `LODGroupManager::CalculateLODMasks` loop with aligned 32 B AVX2 / 16 B SSE2 `0x80` forced-mask skipping, `1/256` refresh cadence, `bsf` active-bit walking with two-line `prefetcht0` lookahead, and an inlined sqrt-free `CalculateLODMask` fast path for forced, culled, and `LODFadeMode.None` groups (bit-exact `cmp edx, 8; jae` parity with Unity `0x4FC5E2`). Cut `CalculateLODMask` samples by `65–74%`. |
| **`UnityShaderPatches`** | `UnityPlayer.dll` (14 sites) | **1. `ShaderPropertySheet::FindPropertyIndex`**: hybrid leaf cave (direct unrolled 1–3, 2-load SSE2 4–7, branchless `cmov` >32, AVX2/SSE2 finish). **2–6. `PropertyLocationFrom` + `GetFloat`/`GetInt`/`GetVector`/`GetMatrix`**: store-to-load-forwarding-free 16 B + 8 B stores + builtin leaf tail-call. **7–14. `PrepareValueParameters` (4 `Full` + 4 `Overriding`)**: eliminates 8 store-to-load forwarding stalls across Render and JobWorker threads. |
| **`UnityLightPatches`** | `UnityPlayer.dll` (5 sites) | **1. `ComputeNeedsPerObjectLights`**: hoisted PPtr lookup, running pointer with `prefetcht0`, `customRenderQueue` pre-check, single `Shader*` load. **2–5. `FindActiveLights`**: removes 3 redundant `EnsureLightDataTransformsUpToDate` calls and replaces the inner scan with a 4-wide sparse bucket walk with `Light*` prefetch. |
| **`UnityUiPatches`** | `UnityPlayer.dll` (`0x673F90`, `0xEC879C`, 2 sites) | **1. `UI::RectTransform::UpdateAnchorPositionIfTransformChanged`**: inline read-before-write guard skipping layout dirtying when coordinates didn't actually change (~80% of HUD writes). **2. `UI::Canvas::UpdateCanvasRectTransform`**: deduplicates the redundant 3-pass anchor/pivot walk. Cut `UpdateAnchorPositionIfTransformChanged` CPU samples by `56–61%`. |
| **`UnityJobWaitPatch`** | `UnityPlayer.dll` (`0x57970E`, 1 site) + `JobsUtility` | Replaces Unity's per-wait `strlen` + `BootConfig` lookup + `sscanf` + `double` division for `"job-system-wait-spin-time-ns"` inside `ujob_wait_for` with a cached QPC tick budget cell (`kernel32!QueryPerformanceFrequency`) and 8× `PAUSE` backoff. Live-tunable via `JobWaitSpinUs` (`-1` = Unity `500 us` default, `0` = immediate sleep, `1..1000` = explicit us), plus optional `JobsUtility.JobWorkerCount` override (`0` = game default). |
| **`UnityMipStreamingPatch`** | `UnityPlayer.dll` (`0x66953B`, 1 site, 13 B inline) | Fixes Unity 2022.3's `TextureStreamingUpdateCamera+0x2BB` bug where per-texture `distSq` was unconditionally overwritten by the last renderer visited instead of taking `min(old_distSq, new_distSq)`. Prevents distant bots or props sharing a texture with a close first-person weapon attachment from pushing the held attachment to the back of `TextureStreamingAdjustWithBudget`'s eviction sort. Zero code cave required. |

### 2.2 Culling, Lighting & Shadow Systems (`Client/Systems/`)

- **`StaticLodCuller` + `LodGroupNative`**: Partitions static level `LODGroup`s into ~24 m spatial cells after raid settle (`125,529` LODGroups in `2,185` cells on *Streets*), strictly excluding dynamic layers (`Loot`, `Interactive`, `PlayerRenderers`, `Player`, `Deadbody`, `Weapon Preview`, `UI`, `Sky`, `LevelBorder`) and moving hierarchies (`Rigidbody`, `Animator`, `Animation`, `InteractableObject`, `Player`, `MovingPlatform`, `WindowBreaker`, `LampController`). Runs AVX2/SSE2 cell classification in `EngineFixesNative.dll` (`EngineFixesClassifyLodCells` / `EngineFixesClassifyOpticCells`) and writes `0x80` forced-culled flags directly into Unity's `LODGroupManager` table while keeping shadow casters within `shadowDistance` and scoped optic frustums intact.
  - **Hardening**: Computes true world-space AABBs from `MeshFilter.sharedMesh.bounds` transformed by `localToWorldMatrix` for renderers disabled at scan time (never collapsing cell spheres to zero); samples `QualitySettings.shadowDistance` in `Update()` rather than `Camera.onPreCull` so DERP overrides never shrink the shadow keep radius; evaluates the `mainCam ∪ opticCam` union in a single pose-cached pass (tracking position, rotation, FOV, and aspect ratio) so `FPS Camera` and `BaseOpticCamera` never ping-pong `TryForceCull`/`Unforce` while scoped; resolves live swap-removed `LODGroup` slots via `*(uint*)(expectedNative + 0x70)` with backpointer validation and clears `0x80` across all Unity per-camera persistent `masks[]` caches on `Unforce()`; and routes `Camera.onPreCull` through `CameraCullTracker` + `CameraCullPolicy` (with a 20-frame multi-camera grace window for throttled secondary cameras) so separate world cameras (freecam, Killcam, UnityExplorer, or standalone `BaseOpticCamera`) automatically take over when `FPS Camera` is disabled or suspend culling with immediate `UnforceAll()` when rendering alongside another live world camera (ignoring auxiliary/preview/orthographic/cubemap/depth/1-2 channel RTs via `GraphicsFormatUtility.GetColorComponentCount`).
- **`CullingManagerOpt`**: Double-buffered atomic dirty-slot `CullingObject` visibility updates, O(1) `SetAutocullVisibility` hook, 20-bucket round-robin light culling (`CullingLightObject` / `CullingAdvancedLightObject`), dense-array `CullingJob` traversal, and stationary frustum skipping (auto-disabled if non-standard subclasses appear).
- **`LightSystemsOpt`**: Drives `BaseLightSystem` (`List<BaseLight>._version`-tracked dense `AreaLight`/`TubeLight` partitions, hoisted `Time.deltaTime`, steady-state `SetPropertyBlock` skip + 1/64 periodic refresh) and `LampSystem` (20-bucket steady schedule with instant promotion for flickering/switching lamps) externally without patching any Mono generic base class.
- **`ShadowCasterCuller` + `ShadowCullMath`**: Splits level `ShadowsOnly` proxies (`164,223` proxies + `3,754` pure-`ShadowsOnly` LODGroups on *Streets*) into separate directional vs local shadow masks (including inactive level lights so lamp switches never lose shadows), prunes dead layers, clamps Layer 21 local-only proxies (`26,861`) to `40/50 m`, spatially culls directional proxies on a `16 m` grid (`15/15/10 m` floor/cushion/hysteresis + `0.5 m` tiny-prop cutoff, configurable down to `0` for exact vanilla), uses a `1 m` stationary idle gate + sqrt-free `NextCellStateSqr`, shares `CameraCullTracker` + `CameraCullPolicy` (matching world shadow-receiving layers as well as managed proxy layers) to track external primary world cameras or call `ShowAll()` immediately during multi-camera frames (with per-frame deduplication across `BaseOpticCamera` and `FPS Camera`), and restores proxies cleanly before `DistantShadow.InvalidateRenderers()`.
- **`DistantShadowIdleGate`**: Pauses the 68,478-object 4K `DistantShadow` depth-pass rebuild loop once warmup completes (confirming a real `MasterCamera` render pass via `Camera.onPostRender` before latching idle pause) until the camera moves `>= 120 m` or the sun shifts `>= 2.0°`, preserving active blend transitions and guarding `!TODSkyProvider.IsAvailable || MasterCamera == null || !MasterCamera.isActiveAndEnabled`.

### 2.3 Rendering & Raid Fixes (`Client/Systems/RaidFixes.cs`, `VolumetricLightOpt.cs`, `MipStreamingFix.cs`)

- **Texture Mipmap Streaming modernization & bugfixes (`MipStreamingFix` + `MipStreamingMath` + `MipStreamingIlPatcher`, paired with `UnityMipStreamingPatch`)**: Strictly dormant when EFT's own `Graphics.MipStreaming` setting is OFF; installs only four lightweight passive budget/setting observer postfixes at startup and lazily patches all active icon/camera/quadtree/scene-load hooks on first activation (keeping `MIP Streaming: OFF` installs completely untouched on `ItemIconCreator` and `TextureQuadTree`), restoring vanilla streaming state symmetrically on disable/teardown.
  - **VRAM-aware budget, upload throughput & cache retention**: Replaces EFT's hardcoded `1024-3850 MB` budgets (which starve on large maps like Streets where `nonStreamingTextureMemory` alone reaches `5.6 GB`, because Unity counts `nonStreamingTextureMemory` inside the same budget) with a dynamic VRAM-scaled budget (`55%` of `SystemInfo.graphicsMemorySize`, capped at `80%`, floored above `max(vanillaMapBudget, nonStreamingMb + 1024 MB)`), preserves map `LevelSettings.MaxMapTextureMemory` across in-raid settings changes, clears the leftover Unity debug flag `Texture.streamingTextureDiscardUnusedMips = false` so mips stay cached across camera turns, keeps `streamingMipmapsRenderersPerFrame` at `512` by default (since `TextureStreamingManager::UpdateRenderers` runs synchronously on the Main Thread and scales linearly at `~0.25 ms/frame` per 512 renderers on Streets), raises gameplay `asyncUploadTimeSlice` (`2 -> 4 ms`), and completely overrides EFT's `MipStreamingBufferSize` and `MipStreamingIOCount` sliders (intercepting `CameraManager.SetMipStreamingBufferSize`/`SetMipStreamingIOCount`) with RAM-scaled auto `asyncUploadBufferSize` (`32 MB` <16 GB, `64 MB` 16-31 GB, `128 MB` 32+ GB; `0 = Auto` F12 override `16..512 MB`) and auto `streamingMipmapsMaxFileIORequests` (`1024` Unity default; `0 = Auto` F12 override `256..4096`), restoring EFT's own slider values symmetrically on disable.
  - **First-person weapon, attachment & hands protection**: Tracks streaming `Texture2D` assets (including inactive alternate optics, backup sights, and toggled attachments) on the local player's active `HandsController.ControllerGameObject`, `PlayerBody.BodySkins[Hands]`, and `_watches` via a shared refcounted `Texture2D.loadAllMips` pinner (frame-0 hands/weapon instance-ID swap detection + `WeaponPrefab.RecalculateObjectInstanceRenderers` trigger + 0.5 s zero-alloc diff), preventing inconsistent EFT bundle flags or `distSq`/metric bugs from blurring held attachments while releasing cleanly on weapon swap, Hideout exit, or raid exit.
  - **Item/Player icon & Inspect window overhaul (100% compatible with `Codex.SharperItemIcons`)**: Patches `ItemIconCreator.<RenderModel>.MoveNext` in-place via a MonoMod `ILContext` `ilmanipulator:` (immune to Mono JIT inlining of the 21 B/28 B methods while bypassing HarmonyX 2.9.0.0's `ILManipulator.WriteTo` bug that rewrites an async `MoveNext` `catch` block's `leave ret` into `leave HandlerEnd` / double `SetResult`) and balances `IconCreatorGraphicsSettings.Prepare`/`Restore` to neutralize `IncreaseMemoryBudgetForIcon` (`maxLevelReduction = 4` + `+100 MB` oscillation), `RestoreMemoryBudget`, and `CameraManager.IncreaseStreamingMipMapBias(+2f/-2f)` that caused live Inspect `WeaponPreview` textures to visibly pop whenever icons refreshed; scans `GetComponentsInChildren<Renderer>(includeInactive: true)` (fixing inactive pooled weapon/mod prefabs and `SkinnedMeshRenderer`s on gear/character icons) with zero-alloc `Material.GetTexturePropertyNameIDs(List<int>)` and captured `GetInstanceID()` deduplication; pins icons at Mip 0 via `loadAllMips = true` with `AsyncLocal`/`try-finally` cleanup so zero pins leak; and adds a tracked `StreamingController` (`bias = -0.5f`) to `WeaponPreviewCamera`.
  - **Camera, Optic, SDMode & Upscaler bias sync**: Replaces `CameraManager.method_3()`'s flat `-1.5f` DLSS/FSR over-bias with exact `log2(scaleRatio) - 0.25f` via `SSAA.GetCurrentSSRatio()`/`GetInputWidth()`/`GetOutputWidth()` on the main camera (eliminating over-fetching on Quality and DLAA while keeping 1:1 `OpticCameraManager._streamingController` free of main-camera upscaler bias, with an optional `OpticCameraMipBiasOffset`), and fixes `SDModeController.RevertSDModeSettings()` restoring a stale `_lastMasterTextureLimit` while MipStreaming is active.
  - **`TextureQuadTree` decal & scene-load upload fixes**: Patches `TextureQuadTree..ctor` via a MonoMod `ILContext` `ilmanipulator:` to stop clobbering/leaking active worker `CancellationTokenSource` instances, locks `Insert` against concurrent additive-scene traversal while fixing `flag` never set `true` and zero-size decals, replaces vanilla `TextureQuadTree.GetMaxMipFactor` / `TextureTreeQuadrant.GetMaxPixelsSizeFactor` with a zero-allocation null-safe traversal (fixing vanilla's `NullReferenceException` when `GetDataList()` returns `null` on non-leaf quadrants, per-node `List` GC churn, and the loop-accumulated `/ uvSpan` blow-up bug), skips non-streaming decal trees and unchanged mip requests (avoiding Unity's native `SetRequestedMipmapLevel`/`ClearRequestedMipmapLevel` `TextureStreamingData` copy-on-write storm when `refcount > 1`), fixes `UpdateTextureRequestedMipMapLevel` writing invalid `-1` to `requestedMipmapLevel`, clears `_texture` mip requests and joins cleanly on `Dispose`/`Shutdown`, synchronizes `_updateParams`/`_results` across live toggles (sleeping outside `_treesLock`), and guards both `LoadScenesFromPresetOperation.LoadPresetAsync` and Hideout `ModernLoadScenesFromPreset.Load` upload boosts with `try/finally` while reconciling gameplay upload buffer/IO settings once scene loads complete.

- **Volumetric light pass & RT fixes (`VolumetricLightOpt` + `VolumetricLightMath`)**:
  - Respects `VolumetricLightRenderer.IsOn == false` (e.g. `ThermalVision` on `BaseOpticCamera`) in `OnPreRender()`, clearing camera and per-light command buffers (`_globalCommandBuffer`, `commandBuffer_1`, `VolumetricLight._commandBuffer` while leaving `_cascadeShadowCommandBuffer` intact) and skipping depth downsample, material updates, and per-light raymarch passes that vanilla ran and discarded.
  - Conservatively frustum-culls registered `Point` and `Spot` `VolumetricLight`s (enclosing sphere/cone with `+1 m` and `+2 deg` margin; `Directional` lights always pass; shadowless `Light.enabled == false` volumetric shafts preserved); skips the entire volumetric GPU pipeline (depth downsample, temp HDR RT, 2x bilateral blurs, upsample, and `BlitAdd`) when zero lights intersect the camera frustum.
  - Fixes `CreateOpticVolumetricRenderTexture()` so optic cameras stop allocating unused `Quarter` HDR/depth RTs (`renderTexture_8`/`9`) in `Half` mode or unused `Half` HDR RT (`renderTexture_6`) in `Quarter` mode, and tracks `_currentResolution != Resolution` in `RecreateRTsIfNeeded()` for live quality changes.
  - Fixes `VolumetricLightRenderer.Update()` so `IsOptic` cameras never run the non-optic screen-size check that destroyed the shared static optic RTs (`renderTexture_5..9`) and allocated full-screen replacements whenever optic resolution differed from camera pixel dimensions, and releases any previously leaked private optic RTs on toggle-ON.

- **Hidden menu video pause**: Pauses hidden main-menu `VideoPlayer` components during raids and resumes them on return to menu (stays active even during A/B pause so video decoding never pollutes benchmarks).
- **Off-camera `AmbientLight` skip**: Skips `AmbientLight` buffer/stencil prep for non-drawing cameras (`Dictionary<int, WeakReference<MonoBehaviour>>`, zero leaked camera refs).
- **Idle GPU waste trims**: Disables `DistantShadow` dual-map blend sampling once the 0.5 s fade finishes, and skips idle fullscreen screen effects (`BloodOnScreen`, stuck death fade, `Grayscale`, `DistortCameraFX`) until actually active.
- **Material-sorted opaque geometry**: Applies `OpaqueSortMode.NoDistanceSort` to the main raid camera to reduce shader/material state churn (restored on raid end / disable).
- **Non-local muzzle shadow removal**: Disables shadow casting on other players'/bots' `MuzzleLight`s via `ConditionalWeakTable<MuzzleLight, LightShadows[]>` (restored symmetrically on raid exit / disable).
- **Failed-spawn & airdrop leak fixes**: Prevents failed bot-spawn `BotCreationData` / `SpawnDelaysService` / bot-renderer dictionary accumulation and fixes landed airdrop rigidbody/static retention using `int` instance IDs only.

### 2.4 Physics & Movement (`Client/Systems/`)

- **`PhysicsFixes`**:
  - **16×16 MBP broadphase**: Applies finer `16×16` multi-box pruning regions cleanly at scene load via `LevelPhysicsSettings.ApplySettings` postfix (preserving map `_regionBounds`, never touching SceneQuery casts).
  - **Auto-guarded `HitCollider` trigger matrix prune (`PhysicsTriggerPolicy`)**: Prunes unused `HitCollider` (Layer 16) vs `Triggers` (Layer 13) overlap pairs with an exact flipped-bit restore mask while scanning all loaded assemblies (and queuing late `AssemblyLoad` events for main-thread scanning plus raid-start retry, using path-first assembly filtering so third-party plugins are never skipped) for third-party `MonoBehaviour` types declaring Unity `OnTriggerEnter`/`OnTriggerStay`/`OnTriggerExit` callbacks (including abstract bases, closed generic bases, and overloaded signatures, while allowing pure vanilla `TriggerWithId` subclasses such as `WTT-ClientCommonLib`'s `SalvageItemTrigger`/`ZoneFlareTrigger` and explicit `IPhysicsTrigger` implementations), and auto-disables cleanly when an external listener is present (e.g. `tarkin.doordash`).
  - **Opt-in steady 60 Hz raid physics accumulator (`CapRaidPhysics60Hz`, default `false`)**: Clean-room fixed-step accumulator (`PhysicsRateMath`) on `PhysicsExtensions.Simulation.SmoothSimulate` holding exact `60.0 Hz` from `61–240 fps`, draining pending `_owed` cleanly across 60 fps oscillations (`58/62 fps` ratio ~`1.00`, strictly clamped to `MaxSmoothPhysicsDeltaTime`), and dropping residual debt only on true hitches.
- **`VaultingPerfOpt`** (auto-yields to `BetterClimbing`): Fixes all 4 vanilla vaulting bugs: `MoveInputTranslator` `VaultingEnd` hold desync (plus Alt-Tab focus release), `MovementContext.AutoVaultingSettingEnabled` leaking onto AI bots/bosses/BTR, idle/airborne/prone/non-local `DoVaultingTick` raycast spam, and `ObstacleCalculatorModel.CalculateMainObstacle`'s ~41 wasted flat-ground raycasts + duplicate plateau checks (`AutoVaultScanHz = 20`).
- **`CombatPhysicsOpt`**: Lossless `ColliderExtrusion.Calculate` disabled-collider guard (stops disabled AI `PlayerOverlapManager` colliders at `(0, 0, 0)` from saturating `OverlapSphereNonAlloc`/`ComputePenetration`), distant `Shell` casing physics cull (`25 m` default, `0` disables), `LaserBeam.LateUpdate` shader-ID/layer cache + distant steady non-local raycast throttle, and distant/behind-camera `VehicleBase.SnapToSurface` BTR throttle (`12.5 Hz`), all resolving the active enabled reference camera (`CameraManager.Instance.Camera`, falling back to `Camera.main` or vanilla pass-through if inactive or during multi-camera suspension).

### 2.5 Memory, GC & Frame Allocations (`Client/Systems/`)

- **`RaidGcController` + `RaidGcMath`**: Opt-in raid GC pause (`PauseRaidGc = false` default) with configurable heap-growth safety valve (`4 GB` default, clamped `>= 1 GB`) and `InventoryGcCoordinator` wrapping `SPT.Custom.MemoryCollectionPatch` into bounded `20 ms` `GarbageCollector.Mode.Manual` slices gated by minimum heap growth (`512 MB`) and cooldown (`45 s`), always restoring `GCMode = Enabled` on raid exit, toggle-off, or teardown.
- **`FrameAllocOpt`**:
  - `ReuseTlsBuffers`: Compiled `DynamicMethod` on `Mono.Net.Security.BufferOffsetSize2.Reset` reusing 16 KB TLS buffers in-place when length matches `InitialSize`.
  - `ReuseEmptyGuiLayout`: Compiled `DynamicMethod` on `GUILayoutUtility.Begin` resetting untouched empty `GUILayoutGroup` entries in-place on `EventType.Layout`.
  - `CacheCloudCommandBuffer`: Hardened `CommandBufferManager.UpdateOnRenderObject` cache with `m_Ptr != IntPtr.Zero` disposal check, `(pixelWidth, pixelHeight, qualityLevel)` invalidation, periodic attachment verification, and `SSAA` refresh.
  - `TrimVanillaFrameAllocs`: Zero-alloc `Weapon.GetUnderbarrelWeapon`/`GetLauncherSlot`, non-`gshared` value-type `MyExtensions.IsNullOrEmpty<char>`, lazy `ImprovementController.Update`, zero-alloc `AmbientLight.DrawStencilShadow`, and cached static `GameWorld` player-tick delegates.

### 2.6 Menu, Trader, Stash & Inventory UI (`Client/Systems/MenuUiOpt.cs`, `MenuUiHelpers.cs`)

- **`FastMongoIdParse`**: Inline zero-alloc 24-char hex parser (`HexParse`) for `MongoID(string)`/`ConvertTimeStamp`/`ConvertCounter`, hoisted `ItemTemplate.IsChildOf` parse, and CWT-cached `HashSet<MongoID>` lookup for `TraderSettings.HandbookEntities.Contains`.
- **`FastItemDeserializer`**: Direct `JObject.Properties()` walk, O(1) `JsonPropertyAttribute` map, and re-entrancy-safe `[ThreadStatic]` `JsonSerializer` reuse for `ItemDeserializer.CreateItem` and `JsonExtensions.ParseJsonTo`.
- **`FastWishlistEvents`**: O(1) array-backed `FastDelegateList` subscriber hubs per `WishlistManager` with full toggle/Hideout drain safety.
- **`FastHandbookLookup`**: `gshared`-safe `object? __instance` prefix on `BaseHandbook<HandbookNode>.IsChildOf` with zero-alloc parent walk and per-snapshot `RootNode` miss cache.
- **`FastFilterPanel`**: Cached `[ThreadStatic]` `Type.IsAssignableFrom` pair table for `FilterPanel.FilterItemByType`, zero-alloc register/unregister, O(1) `HandbookFilterPanel` category index, and redundant `FilterTab.SetInteractable` guards (including `ButtonFeedback`).
- **`TrimTradingItemViewRebuilds`**: Single-pass transparency/visibility in `TradingItemView.SetPrice`/`UpdateInfo`, zero-alloc container grid scan in `SetContainerCanvasGroup`, and unchanged-state `SetActive`/`CanvasGroup`/TMP/`SetNativeSize` guards across `TradingItemView` and `WishlistGridView`.
- **`FastCompoundExtraSize`**: Re-entrancy-safe `[ThreadStatic]` `List<Item>` LIFO traversal with cached concrete `ContainerCollection` subclass dispatch replacing `CompoundItem.CalculateExtraSize`'s `new Stack<Item>()` + `Slot.get_Items` iterator allocations (100% compatible with `ozen.Foldables` postfixes).
- **`FastUiBindableEvents`**: Lazy-promoting Single-Bridge-Delegate `FastDelegateList` hubs stored directly in the event's private backing field (`0` bytes for 0/1-subscriber events, zero CWT ephemerons, 100% immune to Mono JIT inlining of tiny `Invoke`/`Dispose` methods and `async` state machines) across 5 high-churn non-generic events: `Diz.Binding.BindableEvent.Event_0`, `UICanvasScalerController.OnResolutionChanged`, `ItemController.ExamineEvent`, `InventorySelectableItemContext.SelectionContextWrapper.OnItemSelected`, and `ItemContext.OnDisposed`.

---

## 3. Explicit Non-Goals (Permanently Excluded)

To guarantee zero AI-mod breakage, zero visual wallhacks, zero lost loot, and zero menu crashes, EngineFixes permanently excludes:

- Software depth/Hi-Z occlusion culling (zero-bounds wallhack, DLSS/FSR viewport mismatch, transient occluder stickiness).
- Bot `Animator` throttling, speed-scaling, or native animator pausing (breaks `ORBIT` and `SAIN`, causes FOV-entry teleports, moonwalking bots, pooled-weapon bricking, and dead-ragdoll revival).
- Bot IK / `VisualPass` bone suppression (corrupts `CurrentFireport`/`Head` within 40 m).
- Culled bot weapon hiding (triggers `CullUpdateTransforms` fireport freeze and conflicts with `ORBIT`).
- Custom HTTP keep-alive backend sender replacements (Mono `ServicePointScheduler` return-to-menu crashes, main-thread `Task.Wait` deadlocks, zlib UTF-8 fallback storms).
- Bot spawn profile throttling / `LoadBots` replacement / `JobScheduler.FrameTicks` overrides / off-thread `Profile` construction.
- Shortened corpse ragdoll settle timeouts (unlootable corpses behind cover).
- Frame-skipping physics rate hacks, distant environment/bot detail downgrades, and scope-in / PiP dual-camera tricks (owned by `SPT-Dynamic-External-Resolution` / DERP).

---

## 4. Measured Benchmarks

All measurements recorded on **Ryzen 7 9800X3D · 64 GB RAM · RTX 4080 SUPER · Windows 11 26100 · SPT 4.1.6** using [SPT-Telemetry](https://github.com/odt1/SPT-Telemetry) with locked clear weather, frozen camera, interleaved flanking baselines (`Base_0` / `Test_1` / `Base_1` / `Test_2` / `Base_2`), WPR/xperf ETW, and PresentMon.

### 4.1 *Streets* - Interleaved Bracketed A/B (`EngineFixes ON` vs `Disable all fixes`)

| Scenario | Run | EngineFixes ON (`Base_0/1/2` p50) | EngineFixes OFF (`Disabled_1/2` p50) | Frame Delta (95% CI) | FPS Gain | CPU Busy Δ | GPU Busy Δ | Confounds |
|---|---|---:|---:|---:|---:|---:|---:|---|
| *Streets* Unscoped (Low `1c/27m`, `Workers=6`, `Spin=500 us`) | `20261203-235804` | **`5.74 / 5.72 / 5.70 ms`** (~175 FPS) | `7.46 / 7.53 ms` (~133 FPS) | **`-1.74` / `-1.82 ms`** (`[-1.86, -1.69]`) | **`+42 FPS`** (`-24.0%`) | `-1.69..-1.80 ms` | `-0.21..-0.25 ms` | 7/7 PASS (`0.04 ms` spread) |
| *Streets* Unscoped (Low `1c/26m`, `Workers=6`, `Spin=50 us`) | `20261204-000102` | **`5.66 / 5.65 / 5.66 ms`** (~177 FPS) | `7.44 / 7.50 ms` (~134 FPS) | **`-1.78` / `-1.85 ms`** (`[-1.88, -1.73]`) | **`+43 FPS`** (`-24.6%`) | `-1.76..-1.83 ms` | `-0.23..-0.26 ms` | `0.02 ms` spread |
| *Streets* Scoped PiP (Ultra Max `4c/80m`, 16 GB VRAM, pre-NavObs/Vol) | `20261204-045041` | **`8.80 / 8.78 / 8.82 ms`** (~114 FPS) | `11.24 / 11.14 ms` (~89 FPS) | **`-2.45` / `-2.34 ms`** (`[-2.51, -2.30]`) | **`+25 FPS`** (`-21.4%`) | `-2.33..-2.41 ms` | `-0.14..-0.19 ms` | `0.04 ms` spread (`0.5%`, Main `-0.80 ms`, Optic `-1.05 ms`) |
| *Streets* Thermal PiP (Ultra Max `4c/80m`, 16 GB VRAM, pre-NavObs/Vol) | `20261204-045247` | **`8.38 / 8.56 / 8.34 ms`** (~119 FPS) | `11.21 / 11.47 ms` (~88 FPS) | **`-2.74` / `-3.02 ms`** (`[-3.08, -2.70]`) | **`+31 FPS`** (`-25.4%`) | `-2.79..-3.04 ms` | `-0.17..-0.44 ms` | `0.22 ms` spread (Main `-0.90 ms`, Optic `-1.07 ms`) |
| *Streets* Scoped PiP (`2c/40m`, `NavObsLoop` + `VolumetricLightOpt`) | `20261204-060102` | **`7.90 / 7.86 / 8.02 ms`** (~126 FPS) | `10.85 / 10.73 ms` (~93 FPS) | **`-2.96` / `-2.79 ms`** (`[-3.03, -2.74]`) | **`+33 FPS`** (`-26.6%`) | `-2.82..-3.06 ms` | `-0.11..-0.15 ms` | `0.16 ms` spread (`2.0%`, Main `-0.84..-0.87 ms`, Optic `-1.21..-1.22 ms`) |
| *Streets* Thermal PiP (`2c/40m`, `NavObsLoop` + `VolumetricLightOpt`) | `20261204-060300` | **`7.32 / 7.38 / 7.40 ms`** (~136 FPS) | `10.75 / 10.93 ms` (~92 FPS) | **`-3.40` / `-3.54 ms`** (`[-3.60, -3.35]`) | **`+44 FPS`** (`-32.0%`) | `-3.45..-3.65 ms` | `-0.19..-0.25 ms` | `0.08 ms` spread (`1.1%`, Main `-1.00..-1.01 ms`, Optic `-1.11..-1.12 ms`) |

Key telemetry counters verified on *Streets* (including Ultra Max `4`-cascade / `80 m` / `30,325`-caster load):
- `StaticLodCuller`: `86,141-87,165` static LODGroups skipped cleanly at Ultra `80 m` shadow distance (`106,656-107,000` at Low `27 m`) -> `0` OFF every phase. The single-pass `main ∪ optic` union fix (`0235747`) cut `StaticLodCuller` + `LodGroupNative` MainThread share while scoped from `9.65%` (`6,449` samples pre-fix in `20261204-020459`) down to **`0.08%`** (`54` samples total across the entire 5-phase Ultra scoped sweep `20261204-045041`, a **`120x`** reduction).
- `ShadowCasterCuller`: `164,223` static `ShadowsOnly` proxies + `3,754` pure-`ShadowsOnly` LODGroups partitioned (`~188-217` fewer draw calls, `~274-335` fewer SetPass calls, and `-410..854` JobWorker `ProcessShadowCasterNodeVisibility` samples, saving `+14.1%` JobWorker share on Ultra `4`-cascade shadows).
- `MonoRuntimePatches`: Eliminated `350-452` Main-thread `GC_dirty_inner` samples (`-10.0%..-12.8%` Main share) when enabled.
- `Unity.NavObsLoop` + `Unity.NavCrowd`: Cut `NavMeshManager::UpdateNavMeshObstacles` + `GetWorldExtents`/`GetWorldCenterAndAxes`/`GetWorldScaleLossy`/`CalculateGlobalRotation` from `85-100` samples/phase OFF (`2.1-2.5%` Main, or `115-125` post-toggle before the stale-handle fix) down to **`1-8` samples** (`0.03-0.23%` Main, `0` `UpdateNavMeshObstacles`/`GetWorldExtents`/`GetWorldCenterAndAxes` across `Base_0/1/2` with zero post-toggle hysteresis), swinging `PreLate` by **`-0.33..-0.38 ms`** in `20261204-060102` and `20261204-060300`.
- `VolumetricLightOpt`: Verified live across both regular (`060102`) and thermal (`060300`) scopes with `0` errors across all 5 A/B toggle transitions, cutting thermal GPU busy by **`-0.19..-0.25 ms`** and `Optic Draw` by **`-0.19 ms`** (`1.06 ms` ON vs `1.25 ms` OFF).

### 4.2 `MipStreamingFix` + `UnityMipStreamingPatch` Bracketed A/B (*Streets*, High Textures, EFT MipStreaming ON)

Isolated 5-phase interleaved A/B sweeps (`mipstreaming_ab` preset, toggling only `Fix and modernize Texture MipStreaming`, `100%` confound PASS, `0` errors across all live stop-the-world `Unity.MipDistSq` transitions):

| Scenario | Run | `MipStreamingFix` ON (`Base_0/1/2` p50) | `MipStreamingFix` OFF (`OFF_1/2` p50) | Frame Delta (95% CI, ON vs OFF) | CPU Busy Δ | p95 Δ | Quality / VRAM State |
|---|---|---:|---:|---:|---:|---:|---|
| *Streets* Unscoped (High, DLSS Quality, `rpf=512`) | `20261204-201808` | **`5.56 / 5.52 / 5.54 ms`** (`180.5 FPS`) | `5.66 / 5.61 ms` (`177.5 FPS`) | **`-0.12` / `-0.08 ms`** (`[-0.16, -0.06]`) | `-0.12 / -0.10 ms` | `-0.09 / -0.06 ms` | `0` degraded world & `41/41` 1P at Mip 0 vs vanilla `1,566` world & `44/44` 1P dropped to Mip 2 (`+79s/+73s` JobWorker `ReduceToBudget` OFF) |
| *Streets* Scoped PiP + DERP (High, `Optic` bias `0.0`, `FPS Cam` `-1.836`) | `20261204-201945` | **`8.78 / 8.75 / 8.69 ms`** (`114.4 FPS`) | `8.96 / 8.84 ms` (`112.4 FPS`) | **`-0.19` / `-0.12 ms`** (`[-0.27, -0.06]`) | `-0.22 / -0.14 ms` | **`-0.66 / -0.18 ms`** | Jitter `-8..-11%` (`0.58 ms` ON vs `0.63-0.64 ms` OFF), `0` anomalies, `0` budget deficit |

Live *Streets* GPU VRAM breakdown (`mip_raid_on.json`, RTX 4080 SUPER 16 GB, `8,825 MB` auto budget):
- **Streaming `Texture2D` (`9,265` textures)**: **`2,562 MB` loaded** vs **`8,249 MB` full Mip-0 footprint** (**`5.69 GB` VRAM saved** with `0` degraded streaming textures and `41/41` held 1P textures pinned at Mip 0).
- **Non-streaming `Texture2D` (`6,862` textures)**: `5,072 MB` estimated (`5,082 MB` reported by Unity `nonStreamingTextureMemory` - why vanilla's `3,350 MB` *Streets* budget left `-2,230 MB` headroom); top 25 largest 4096x4096 non-streaming textures are particle/decal flipbooks (`Puff_Vert*`, `Puff_Dusty*`, `Sparks_*`, `Blood_Decal_Wall`, `21.33 MB` each).
- **Other GPU allocations**: `1,824 MB` created `RenderTexture`s (`307`), `1,258 MB` `Texture2DArray` (`164`), `53.5 MB` `Cubemap` (`74`), `25.5 MB` `Texture3D` (`8`).

### 4.3 10-Minute Full Raid Endurance & Compatibility Smoke (*Lighthouse*, `AsOnline` Bots + `ORBIT` + `SAIN`)

Full 7-stage automated smoke run (`20261204-040336_lighthouse_enginefixes_lighthouse_10m`, default settings, `15-25` live bots including `ExUsec` Rogues, PMCs, Scavs, and Zryachiy):
- **Stability & safety**: **`0` `EngineFixes` errors or warnings**, `0` crashes, `0` dropped PresentMon frames, `0` `EngineFixes` post-raid static leaks across `74` tracked raid objects, `0` `gshared` hazards, clean `38.1 s` raid load and `3.7 s` raid unload back to Main Menu.
- **Mono heap endurance**: `4,338.6 MB -> 4,254.1 MB` (`-84.5 MB` net over `586 s`).
- **Live combat performance**: `109.7 FPS` p50 (`9.11 ms`, `18` bots, mid-raid); `87.4 FPS` unscoped / `70.0 FPS` scoped (`11.45 / 14.29 ms`, `16` bots, `5` in combat, `50` skinned meshes, `1,607` scoped frames + `350` ADS transitions), with `StaticLodCuller` + `LodGroupNative` at just `0.75%` Main and `ShadowCasterCuller:Step` at `0.02%` Main.

### 4.4 `JobWaitSpinUs` × `JobWorkerThreads` Replicated Grid (*Streets* Unscoped, 9800X3D 8C/16T)

Two independent 21-phase interleaved sweeps (`20261204-030621`, spread `0.07 ms` and `20261204-031317`, spread `0.13 ms`) against flanking `Base_*` (`Workers=6`, `Spin=50 us`):

| Configuration | Run 1 (`030621`) Δmedian (95% CI) | Run 2 (`031317`) Δmedian (95% CI) | Main Draw Δ | Takeaway |
|---|---:|---:|---:|---|
| **`W6_Spin500`** (`Workers=6`, **`Spin=-1` / `500 us` cached**) | **`-0.11 ms [-0.16, -0.07]`** (`5.79 ms`) | **`-0.12 ms [-0.17, -0.07]`** (`5.79 ms`) | **`-0.23 / -0.20 ms`** | **Clear winner (`5.79 ms` in both runs)** |
| `Vanilla_W7_PatchOff` (`Workers=7`, patch OFF, `500 us`) | `-0.09 ms [-0.13, -0.03]` (`5.77 ms`) | `-0.11 ms [-0.16, -0.08]` (`5.85 ms`) | `-0.20 / -0.24 ms` | Same `500 us` wakeup win, `+58%` more spin CPU (`QPC`+`ujob_wait_for`) |
| `W6_Spin100` (`100 us`) | `-0.03 ms [-0.07, +0.02]` | `+0.05 ms [+0.01, +0.10]` | `0.00 / +0.01 ms` | Still falls asleep mid-`Main Draw` |
| `Base` (`W6_Spin50`), `W6_Spin25`, `W6_Spin10` | `0.00..+0.01 ms` | `-0.02..+0.01 ms` | `0.00..+0.01 ms` | `+0.11 ms` slower than `500 us` |
| `W6_Spin0` / `W7_Spin0` (`0 us`, immediate sleep) | `+0.01 / +0.02 ms` | `+0.07 / +0.07 ms` | `+0.00..-0.05 ms` | Worst spin latency (`lane_try_steal` drops `64 -> 13` samples) |
| `W7_Spin50` / `W5_Spin50` | `+0.10 / +0.10 ms` | `+0.03 / -0.04 ms` | `-0.07..-0.15 ms` | `6`–`7` workers optimal on 8C/16T |
| `W4_Spin50` (`4` workers) | `+0.18 ms [+0.13, +0.24]` | `+0.12 ms [+0.07, +0.16]` | `-0.10 / -0.10 ms` | Clearly worker-starved |

**Why `500 us` (`-1`, default) wins decisively**: Reducing `JobWaitSpinUs` to `0–100 us` puts the Main thread into Windows kernel sleep mid-`Main Draw` instead of letting it steal and finish `150–400 us` render jobs (`lane_try_steal` drops from `64` to `13` samples), costing **`+0.20..+0.23 ms`** in `Main Draw` and **`+0.11..+0.12 ms`** net frametime. Keeping `JobWaitSpinUs = -1` (`500 us` cached) with `FastUnityJobWait = true` preserves the full work-stealing benefit while cutting spin-loop `QPC`/`ujob_wait_for` samples by **`-37%`** (`125 -> 79` samples).

### 4.5 Main Menu, Trader, Stash & Flea Stutter / Allocation Purge

Paired interactive Main Menu / Trader / Stash / Flea / Tasks profiling (20 s active ETW + PresentMon + Mono BDWGC allocation profiler):

| Metric | Vanilla Baseline | With Menu/UI & Alloc Fixes | Delta |
|---|---:|---:|---:|
| Max menu hitch | `463.5 ms` | **`204.9 ms`** | **`-55.8%`** |
| `>= 200 ms` freezes | `6` | **`1`** | **`-83.3%`** |
| `>= 100 ms` freezes | `17` | **`5`** | **`-70.6%`** |
| `>= 50 ms` stutters | `45` | **`20`** | **`-55.6%`** |
| p99 frametime | `71.11 ms` | **`25.91 ms`** | **`-63.6%`** |
| p95 frametime | `11.15 ms` | **`7.59 ms`** | **`-31.9%`** |
| Jitter | `2.98 ms` | **`1.32 ms`** | **`-55.7%`** |
| Active menu allocation rate | `21.194 MB/s` | **`10.695 MB/s`** | **`-49.5%`** |
| Idle main menu allocation rate (`ODT-EngineFixes 0.13.0`) | `1.251 MB/s` | **`0.259 MB/s`** (`0.083 MB/s` Main, `0` GC) | **`-79.3%`** |
| UI rebuild hooks / frame (`TradingItemView` layouts) | `359.27 /f` | **`220.10 /f`** (`-83.8%` on `ItemViewBottomLayoutGroup`) | **`-38.7%`** |

Verified **`0.000 MB/s`** on every targeted allocator in `ODT-EngineFixes 0.13.0`: `CompoundItem.CalculateExtraSize` (was `0.593 MB/s`), `JsonConverter[]` (`0.856 MB/s`), `WishlistManager` (`0.501 MB/s`), `MongoID`/`HandbookEntities` (`0.301 MB/s`), `BaseHandbook.IsChildOf` (`0.283 MB/s`), `FilterPanel` (`0.223 MB/s`), `Diz.Binding.BindableEvent` (`0.173 MB/s`), `UICanvasScalerController.OnResolutionChanged` (`0.099 MB/s`), and `ItemController.ExamineEvent` (`0.071 MB/s`).

---

## 5. Configuration Schema (F12)

EngineFixes exposes **7 sections** (`65` config entries, zero forbidden BepInEx key characters):

- **Standard (visible by default)**:
  - `1. Engine Core Optimizations`: `Enable core engine speedups` (`true`), `Job worker threads (0 for game default)` (`0`).
  - `2. Visibility, Lighting, and Shadows`: `Enable visibility, lighting, and shadow optimizations` (`true`).
  - `3. Graphics, Textures, and Raid Fixes`: `Enable graphics and raid bug fixes` (`true`), `Fix and modernize Texture MipStreaming` (`true`).
  - `4. Physics and Movement`: `Enable physics and movement fixes` (`true`), `Cap raid physics simulation at 60 Hz` (`false`).
  - `5. Memory and Stutter Reduction`: `Enable memory and stutter reductions` (`true`), `Keep GC paused during raids (high-RAM PCs)` (`false`).
  - `6. Menu and UI Performance`: `Enable menu, stash, and trader speedups` (`true`).
  - `7. Troubleshooting and Benchmarks`: `Disable all fixes (A/B test)` (`false`, always resets to `false` on launch).
- **Advanced (`IsAdvanced = true`)**: Individual toggle switches and tuning knobs for every core engine patch group, `JobWaitSpinUs` (`-1..1000`), `ShadowProxyMinSize` (`0..1.5 m`), `DistantShadow` idle move/sun thresholds (`120 m` / `2.0°`), MipStreaming budget/throughput/1P-protection/optic-bias knobs (`55%` VRAM auto / explicit MB / `512` rpf / `4 ms` slice / `0 = Auto` upload buffer MB / `0 = Auto` max IO requests / `ProtectFirstPersonWeaponMips` / `OpticCameraMipBiasOffset`), `AutoVaultScanHz` (`20`), `ShellPhysicsMaxDistance` (`25 m`), `RaidGcHeadroomGb` (`4 GB`), `InventoryGcMinGrowthMb` (`512 MB`) / cooldown (`45 s`), all 8 Menu/UI sub-fixes, and `Write detailed startup diagnostics to log`.

---

## 6. Building & Verification from Source

Requirements: `.NET 10 SDK`, MSYS2 UCRT64 (`gcc`, `as`, `objcopy`, `strip`), and an SPT 4.1.6 install.

```powershell
# 1. Build EngineFixesNative.dll (MSYS2 UCRT64 via Git Bash; imports KERNEL32 + UCRT only)
bash Native/build.sh

# 2. Assemble & verify all 18 x86-64 GAS native patches against runtime binaries and C harnesses
bash tools/asm/verify_all.sh

# 3. Build Release plugin (stages BepInEx/plugins/ODT-EngineFixes/)
dotnet build Client/EngineFixes.Client.csproj -c Release -p:SptPath="C:\Games\SPT"

# 4. Run automated offline test suite (16/16 tests: PatchBytesSafe 250-cycle + concurrent multi-patcher/churn stress,
#    SIMD cell classifier parity, CameraCullPolicy, PhysicsTriggerPolicy, MipStreamingIlPatcher + live Assembly-CSharp IL,
#    MipStreamingMath, VolumetricLightMath, PhysicsRateMath, ShadowCullMath, RaidGcMath, HexParse, FastDelegateList,
#    65-key config audit, and 177 live PE metadata targets)
dotnet run --project Tests/EngineFixes.Tests/EngineFixes.Tests.csproj -c Release

# 5. Build a release ZIP into dist/ODT-EngineFixes-<version>.zip
pwsh -NoProfile -File tools/package.ps1
```
