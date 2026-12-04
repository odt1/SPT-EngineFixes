using System;
using BepInEx.Configuration;
using Unity.Jobs.LowLevel.Unsafe;

namespace EngineFixes.Config;

internal static class Settings
{
    public const string SectionNative = "1. Native Runtime Patches";
    public const string SectionCulling = "2. Culling and Shadows";
    public const string SectionRendering = "3. Rendering and Raid Fixes";
    public const string SectionPhysics = "4. Physics and Movement";
    public const string SectionMemory = "5. Memory and GC";
    public const string SectionMenuUi = "6. Menu and UI Performance";
    public const string SectionDiagnostics = "7. Diagnostics and A/B";

    // Section 1: Native Runtime Patches
    public static ConfigEntry<bool> EnableNativePatches = null!;
    public static ConfigEntry<int> JobWorkerThreads = null!;
    public static ConfigEntry<bool> FastMonoWriteBarriers = null!;
    public static ConfigEntry<bool> SkipMonoCoopGcStubs = null!;
    public static ConfigEntry<bool> FastUnityCoreLoops = null!;
    public static ConfigEntry<bool> FastUnityLodLoopV2 = null!;
    public static ConfigEntry<bool> FastUnityShaderProps = null!;
    public static ConfigEntry<bool> FastUnityLightLoops = null!;
    public static ConfigEntry<bool> FastUnityUiPass = null!;
    public static ConfigEntry<bool> FastUnityJobWait = null!;
    public static ConfigEntry<int> JobWaitSpinUs = null!;

    // Section 2: Culling and Shadows
    public static ConfigEntry<bool> EnableCullingAndShadows = null!;
    public static ConfigEntry<bool> StaticLodCull = null!;
    public static ConfigEntry<bool> OptimizeCullingManager = null!;
    public static ConfigEntry<bool> OptimizeLightSystems = null!;
    public static ConfigEntry<bool> CullShadowProxies = null!;
    public static ConfigEntry<float> ShadowProxyMinSize = null!;
    public static ConfigEntry<bool> PauseIdleDistantShadows = null!;
    public static ConfigEntry<float> DistantShadowMoveMeters = null!;
    public static ConfigEntry<float> DistantShadowSunDeg = null!;

    // Section 3: Rendering and Raid Fixes
    public static ConfigEntry<bool> EnableRenderingAndRaidFixes = null!;
    public static ConfigEntry<bool> PauseHiddenMenuVideos = null!;
    public static ConfigEntry<bool> FixAmbientAndSpawnLeaks = null!;
    public static ConfigEntry<bool> TrimIdleGpuPasses = null!;
    public static ConfigEntry<bool> OptimizeVolumetricLights = null!;
    public static ConfigEntry<bool> FixMipStreaming = null!;
    public static ConfigEntry<int> MipStreamingVramBudgetPercent = null!;
    public static ConfigEntry<int> MipStreamingMemoryBudgetMb = null!;
    public static ConfigEntry<int> MipStreamingRenderersPerFrame = null!;
    public static ConfigEntry<int> MipStreamingUploadTimeSliceMs = null!;
    public static ConfigEntry<int> MipStreamingUploadBufferMb = null!;
    public static ConfigEntry<int> MipStreamingMaxIoRequests = null!;
    public static ConfigEntry<bool> ProtectFirstPersonWeaponMips = null!;
    public static ConfigEntry<float> OpticCameraMipBiasOffset = null!;
    public static ConfigEntry<bool> SortOpaqueByMaterial = null!;
    public static ConfigEntry<bool> DisableOtherMuzzleShadows = null!;
    public static ConfigEntry<bool> CacheCloudCommandBuffers = null!;

    // Section 4: Physics and Movement
    public static ConfigEntry<bool> EnablePhysicsAndMovement = null!;
    public static ConfigEntry<bool> CapRaidPhysics60Hz = null!;
    public static ConfigEntry<bool> FinerPhysicsBroadphase = null!;
    public static ConfigEntry<bool> SkipUnusedHitTriggers = null!;
    public static ConfigEntry<bool> FixVaultingRaycasts = null!;
    public static ConfigEntry<int> AutoVaultScanHz = null!;
    public static ConfigEntry<bool> OptimizeCombatPhysics = null!;
    public static ConfigEntry<float> ShellPhysicsMaxDistance = null!;

    // Section 5: Memory and GC
    public static ConfigEntry<bool> EnableMemoryAndAllocOpt = null!;
    public static ConfigEntry<bool> PauseRaidGc = null!;
    public static ConfigEntry<int> RaidGcHeadroomGb = null!;
    public static ConfigEntry<bool> CoordinateInventoryGc = null!;
    public static ConfigEntry<int> InventoryGcMinGrowthMb = null!;
    public static ConfigEntry<int> InventoryGcCooldownSec = null!;
    public static ConfigEntry<bool> ReuseTlsBuffers = null!;
    public static ConfigEntry<bool> ReuseEmptyGuiLayout = null!;
    public static ConfigEntry<bool> TrimVanillaFrameAllocs = null!;

    // Section 6: Menu and UI Performance
    public static ConfigEntry<bool> EnableMenuAndUiOpt = null!;
    public static ConfigEntry<bool> FastMongoIdParse = null!;
    public static ConfigEntry<bool> FastItemDeserializer = null!;
    public static ConfigEntry<bool> FastWishlistEvents = null!;
    public static ConfigEntry<bool> FastHandbookLookup = null!;
    public static ConfigEntry<bool> FastFilterPanel = null!;
    public static ConfigEntry<bool> TrimTradingItemViewRebuilds = null!;
    public static ConfigEntry<bool> FastCompoundExtraSize = null!;
    public static ConfigEntry<bool> FastUiBindableEvents = null!;

    // Section 7: Diagnostics and A/B
    public static ConfigEntry<bool> DisableAllFixes = null!;
    public static ConfigEntry<bool> DetailedPatchLogging = null!;

    public static void Init(ConfigFile config)
    {
        int maxWorkers = 16;
        try
        {
            maxWorkers = Math.Max(1, JobsUtility.JobWorkerMaximumCount);
        }
        catch
        {
            maxWorkers = Math.Max(1, Environment.ProcessorCount - 1);
        }

        // Section 1: Native Runtime Patches
        EnableNativePatches = BindStandard(config, SectionNative,
            "Enable native runtime patches", true,
            "Master switch for verified Mono and UnityPlayer x86-64 native code optimizations (write barriers, culling/LOD/shader/light/UI/job-wait loops). All native patches verify exact PDB build ID and instruction bytes and patch stop-the-world safely.",
            100);

        JobWorkerThreads = BindStandard(config, SectionNative,
            "Job worker threads (0 for game default)", 0,
            "Override Unity JobsUtility.JobWorkerCount. Leave at 0 to keep the game default.",
            90, new AcceptableValueRange<int>(0, maxWorkers));

        FastMonoWriteBarriers = BindAdvanced(config, SectionNative,
            "Faster Mono write barriers", true,
            "Skip redundant atomic CAS on already-dirty GC cards (GC_dirty_inner) and bypass dead cooperative-GC checks on field reference stores (mono_gc_wbarrier_set_field).",
            80);

        SkipMonoCoopGcStubs = BindAdvanced(config, SectionNative,
            "Skip dead Mono cooperative-GC stubs", true,
            "Short-circuit four cooperative-GC safe-region entry/exit stubs that always no-op under Unity preemptive suspend policy.",
            75);

        FastUnityCoreLoops = BindAdvanced(config, SectionNative,
            "Faster Unity culling and renderer loops", true,
            "SIMD visibility flag scans (SceneAfterCullingOutputReady, NotifyInvisible), lockless IsStateMachineBehaviour check, O(1) LightManager count, and prefetched stationary NavMeshObstacle fast-skip with stale crowd handle cleanup.",
            70);

        FastUnityLodLoopV2 = BindAdvanced(config, SectionNative,
            "Faster Unity LOD loop v2", true,
            "AVX2/SSE2 0x80 forced-mask skip with inlined sqrt-free CalculateLODMask fast path in LODGroupManager::CalculateLODMasks.",
            65);

        FastUnityShaderProps = BindAdvanced(config, SectionNative,
            "Faster Unity shader property lookups and packing", true,
            "SIMD ShaderPropertySheet::FindPropertyIndex, STLF-free shader property getters, and 8 store-to-load forwarding fixes in PrepareValueParameters.",
            60);

        FastUnityLightLoops = BindAdvanced(config, SectionNative,
            "Faster Unity light culling loops", true,
            "Hoisted lookups in ComputeNeedsPerObjectLights and 4-wide sparse bucket scanning with deduplicated transform updates in FindActiveLights.",
            55);

        FastUnityUiPass = BindAdvanced(config, SectionNative,
            "Faster Unity UI RectTransform and Canvas pass", true,
            "Read-before-write guard on UI::RectTransform::UpdateAnchorPositionIfTransformChanged and 3-pass anchor/pivot walk deduplication in UI::Canvas.",
            50);

        FastUnityJobWait = BindAdvanced(config, SectionNative,
            "Faster Unity job-wait spin loop", true,
            "Cache the QPC spin tick budget in ujob_wait_for instead of re-reading BootConfig and running sscanf on every wait.",
            45);

        JobWaitSpinUs = BindAdvanced(config, SectionNative,
            "Job-wait spin time override in microseconds (negative for default)", -1,
            "Explicit spin duration for ujob_wait_for in microseconds (-1 uses Unity default 500 us; 0 sleeps immediately).",
            40, new AcceptableValueRange<int>(-1, 1000));

        // Section 2: Culling and Shadows
        EnableCullingAndShadows = BindStandard(config, SectionCulling,
            "Enable culling and shadow optimizations", true,
            "Master switch for static LOD frustum/distance culling, CullingManager and LightSystem optimizations, static shadow-proxy culling, and DistantShadow idle gating.",
            100);

        StaticLodCull = BindAdvanced(config, SectionCulling,
            "Skip LOD work for out-of-view and distant static objects", true,
            "Spatially partitions static LODGroups and skips out-of-view and beyond-cutoff groups via UnityPlayer native forced-LOD slots while keeping nearby shadow casters and scoped optics intact.",
            90);

        OptimizeCullingManager = BindAdvanced(config, SectionCulling,
            "Optimize CullingManager and CullingJob loops", true,
            "Double-buffered dirty-slot visibility updates, 20-bucket round-robin light culling, and dense CullingJob traversal.",
            80);

        OptimizeLightSystems = BindAdvanced(config, SectionCulling,
            "Optimize BaseLight and Lamp systems", true,
            "Drives BaseLightSystem and LampSystem with dense version-tracked lists and steady-state bucketing without patching Mono generic base methods.",
            70);

        CullShadowProxies = BindAdvanced(config, SectionCulling,
            "Cull distant shadow-only proxies", true,
            "Prunes dead-layer static ShadowsOnly proxies, clamps Layer 21 local proxies, and spatially culls distant directional shadow proxies beyond shadow distance.",
            60);

        ShadowProxyMinSize = BindAdvanced(config, SectionCulling,
            "Hide tiny shadow-only props below (m)", 0.5f,
            "Minimum bounding-sphere radius for static ShadowsOnly shadow proxies (0 keeps exact vanilla behavior).",
            55, new AcceptableValueRange<float>(0f, 1.5f));

        PauseIdleDistantShadows = BindAdvanced(config, SectionCulling,
            "Pause distant shadow rebuild when sun is still", true,
            "Pauses DistantShadow 68k-object depth rebuilds after warmup until camera movement or sun angle crosses thresholds.",
            50);

        DistantShadowMoveMeters = BindAdvanced(config, SectionCulling,
            "Distant shadow idle camera move threshold (m)", 120f,
            "Camera travel distance in meters that triggers a fresh DistantShadow rebuild while idle-gated.",
            45, new AcceptableValueRange<float>(10f, 400f));

        DistantShadowSunDeg = BindAdvanced(config, SectionCulling,
            "Distant shadow idle sun angle threshold (deg)", 1.0f,
            "Sun direction change in degrees that triggers a fresh DistantShadow rebuild while idle-gated.",
            40, new AcceptableValueRange<float>(0.1f, 5.0f));

        // Section 3: Rendering and Raid Fixes
        EnableRenderingAndRaidFixes = BindStandard(config, SectionRendering,
            "Enable rendering and raid fixes", true,
            "Master switch for menu video pausing, off-camera AmbientLight skipping, GPU waste trims, material opaque sorting, non-local muzzle shadow removal, cloud buffer caching, and spawn/airdrop leak fixes.",
            100);

        PauseHiddenMenuVideos = BindAdvanced(config, SectionRendering,
            "Pause hidden menu videos", true,
            "Pauses hidden main-menu VideoPlayer components during raids and resumes them on return to menu.",
            90);

        FixAmbientAndSpawnLeaks = BindAdvanced(config, SectionRendering,
            "Skip off-camera ambient lighting and fix spawn leaks", true,
            "Skips AmbientLight buffer updates for non-drawing cameras and fixes vanilla bot-renderer, SpawnDelaysService, and landed airdrop rigidbody leaks.",
            80);

        TrimIdleGpuPasses = BindAdvanced(config, SectionRendering,
            "Skip completed distant shadow blends and idle screen effects", true,
            "Disables DistantShadow dual-map blend sampling once the blend finishes and skips idle BloodOnScreen, DeathFade, Grayscale, and DistortCameraFX fullscreen blits.",
            70);

        OptimizeVolumetricLights = BindAdvanced(config, SectionRendering,
            "Optimize volumetric light passes and render textures", true,
            "Skips VolumetricLightRenderer pre-pass and post-render GPU passes when IsOn is false (e.g. thermals) or no volumetric lights intersect the camera frustum, stops optic cameras from allocating unused quarter-res RTs in Half mode, and prevents Update from destroying shared static optic RTs.",
            65);

        FixMipStreaming = BindStandard(config, SectionRendering,
            "Fix and modernize MipStreaming", true,
            "Fixes EFT and Unity Texture Mipmap Streaming bugs when MipStreaming is enabled in game graphics settings: VRAM-aware memory budget, disables debug discardUnusedMips thrashing, native TextureStreamingUpdateCamera distSq min() bugfix, first-person weapon/attachment/hands Mip-0 protection, ItemIconCreator/Inspect/SharperItemIcons fixes, camera/upscaler bias sync, and TextureQuadTree decal fixes. Dormant when game MipStreaming is off.",
            64);

        MipStreamingVramBudgetPercent = BindAdvanced(config, SectionRendering,
            "MipStreaming VRAM budget percent", 55,
            "Percentage of dedicated GPU VRAM allocated to Texture Mipmap Streaming when explicit MB override is 0 (capped at 80% VRAM and kept above non-streaming texture usage).",
            63, new AcceptableValueRange<int>(25, 80));

        MipStreamingMemoryBudgetMb = BindAdvanced(config, SectionRendering,
            "MipStreaming explicit memory budget (MB, 0 for auto)", 0,
            "Explicit QualitySettings.streamingMipmapsMemoryBudget in MB. Leave at 0 to auto-scale from GPU VRAM.",
            62, new AcceptableValueRange<int>(0, 24576));

        MipStreamingRenderersPerFrame = BindAdvanced(config, SectionRendering,
            "MipStreaming renderers processed per frame", 512,
            "QualitySettings.streamingMipmapsRenderersPerFrame. Runs synchronously on the Main Thread and scales CPU cost linearly (~0.25 ms/frame at 512 on Streets; 2048 costs ~1.0 ms/frame). Keep at 512 for best FPS.",
            61, new AcceptableValueRange<int>(128, 4096));

        MipStreamingUploadTimeSliceMs = BindAdvanced(config, SectionRendering,
            "MipStreaming async upload time slice (ms)", 4,
            "QualitySettings.asyncUploadTimeSlice during gameplay (vanilla default 2 ms). Higher values upload streamed mips faster on modern SSDs and GPUs.",
            60, new AcceptableValueRange<int>(2, 16));

        MipStreamingUploadBufferMb = BindAdvanced(config, SectionRendering,
            "MipStreaming async upload buffer (MB, 0 for auto)", 0,
            "QualitySettings.asyncUploadBufferSize in MB (completely overrides EFT's 16-64 MB menu slider while active). Leave at 0 to auto-scale from system RAM (32 MB <16 GB, 64 MB 16-31 GB, 128 MB 32+ GB; doubled temporarily during scene loads).",
            59, new AcceptableValueRange<int>(0, 512));

        MipStreamingMaxIoRequests = BindAdvanced(config, SectionRendering,
            "MipStreaming max file IO requests (0 for auto)", 0,
            "QualitySettings.streamingMipmapsMaxFileIORequests (completely overrides EFT's 256-1024 disk usage intensity slider while active). Leave at 0 for auto (1024, Unity default).",
            58, new AcceptableValueRange<int>(0, 4096));

        ProtectFirstPersonWeaponMips = BindAdvanced(config, SectionRendering,
            "Keep first-person weapon and hands at Mip 0", true,
            "Pins streaming textures on the local player active held weapon, attachments, and first-person hands at Mip 0 via refcounted loadAllMips so inconsistent asset flags and metrics never blur held gear.",
            57);

        OpticCameraMipBiasOffset = BindAdvanced(config, SectionRendering,
            "Optic camera MipStreaming bias offset", 0.0f,
            "Additional StreamingController.streamingMipmapBias offset applied to the PiP OpticCamera (positive values reduce scoped VRAM spikes, 0 keeps native sharpness).",
            56, new AcceptableValueRange<float>(-1.0f, 2.0f));

        SortOpaqueByMaterial = BindAdvanced(config, SectionRendering,
            "Sort opaque level geometry by material", true,
            "Sets OpaqueSortMode.NoDistanceSort on the main raid camera to reduce shader/material state changes.",
            55);

        DisableOtherMuzzleShadows = BindAdvanced(config, SectionRendering,
            "Disable shadows on other players muzzle flashes", true,
            "Turns off shadow casting on non-local MuzzleLight components to avoid per-shot shadow pass spikes.",
            50);

        CacheCloudCommandBuffers = BindAdvanced(config, SectionRendering,
            "Cache cloud camera command buffers", true,
            "Caches CommandBufferManager cloud lookup entries with disposal and resolution-change validation.",
            40);

        // Section 4: Physics and Movement
        EnablePhysicsAndMovement = BindStandard(config, SectionPhysics,
            "Enable physics and movement optimizations", true,
            "Master switch for 16x16 physics broadphase regions, unused HitCollider trigger pruning, vaulting raycast fixes, and combat physics trims.",
            100);

        CapRaidPhysics60Hz = BindStandard(config, SectionPhysics,
            "Cap raid physics simulation at 60 Hz", false,
            "Opt-in steady 60 Hz fixed-step accumulator for PhysicsExtensions.Simulation.SmoothSimulate above 60 fps (clamped to MaxSmoothPhysicsDeltaTime; passes through below 60 fps).",
            90);

        FinerPhysicsBroadphase = BindAdvanced(config, SectionPhysics,
            "Use finer 16x16 physics broadphase regions", true,
            "Applies 16x16 multi-box pruning broadphase subdivisions cleanly on scene load in LevelPhysicsSettings.ApplySettings.",
            80);

        SkipUnusedHitTriggers = BindAdvanced(config, SectionPhysics,
            "Skip unused HitCollider trigger checks", true,
            "Ignores unused HitCollider layer trigger pairs unless an external mod registers an unchecked trigger listener (auto-disables safely if detected).",
            70);

        FixVaultingRaycasts = BindAdvanced(config, SectionPhysics,
            "Fix vaulting raycast waste", true,
            "Fixes 4 vanilla auto-vaulting raycast waste bugs (automatically yields when BetterClimbing is installed).",
            60);

        AutoVaultScanHz = BindAdvanced(config, SectionPhysics,
            "Auto-vault scan rate (Hz)", 20,
            "Maximum automatic vaulting grid-scan frequency in Hz when Fix vaulting raycast waste is active.",
            55, new AcceptableValueRange<int>(10, 120));

        OptimizeCombatPhysics = BindAdvanced(config, SectionPhysics,
            "Optimize combat physics and dead colliders", true,
            "Skips disabled colliders in ColliderExtrusion, culls distant Shell physics, caches LaserBeam lookups, and throttles distant out-of-view BTR surface snaps.",
            50);

        ShellPhysicsMaxDistance = BindAdvanced(config, SectionPhysics,
            "Shell casing physics max distance (m, 0 for game default)", 25f,
            "Maximum distance from the player camera at which ejected shell casings simulate physics bounces (0 restores vanilla).",
            45, new AcceptableValueRange<float>(0f, 200f));

        // Section 5: Memory and GC
        EnableMemoryAndAllocOpt = BindStandard(config, SectionMemory,
            "Enable memory and allocation optimizations", true,
            "Master switch for Mono TLS buffer reuse, empty OnGUI layout reuse, and vanilla per-frame allocation trims.",
            100);

        PauseRaidGc = BindStandard(config, SectionMemory,
            "Keep GC paused during raids (high-RAM PCs)", false,
            "Opt-in: keeps Mono GC disabled during raids to prevent mid-fight GC hitches, with an automatic heap-growth safety valve and optional bounded inventory GC slices.",
            90);

        RaidGcHeadroomGb = BindAdvanced(config, SectionMemory,
            "Force raid GC cleanup after heap growth (GB)", 4,
            "Maximum Mono heap growth in GB during a raid before triggering a safety collection when raid GC pause is active.",
            80, new AcceptableValueRange<int>(1, 32));

        CoordinateInventoryGc = BindAdvanced(config, SectionMemory,
            "Coordinate inventory incremental GC (20 ms slices)", true,
            "Wraps SPT inventory GC to run bounded 20 ms incremental slices in Manual mode after minimum growth and cooldown when raid GC pause is enabled.",
            75);

        InventoryGcMinGrowthMb = BindAdvanced(config, SectionMemory,
            "Inventory GC minimum heap growth (MB)", 512,
            "Minimum Mono heap growth in MB before inventory open triggers an incremental GC slice.",
            70, new AcceptableValueRange<int>(128, 4096));

        InventoryGcCooldownSec = BindAdvanced(config, SectionMemory,
            "Inventory GC cooldown (seconds)", 45,
            "Minimum seconds between inventory incremental GC slices.",
            65, new AcceptableValueRange<int>(5, 300));

        ReuseTlsBuffers = BindAdvanced(config, SectionMemory,
            "Reuse Mono TLS stream buffers", true,
            "Reuses Mono.Net.Security.BufferOffsetSize2 backing arrays when buffer length matches InitialSize.",
            60);

        ReuseEmptyGuiLayout = BindAdvanced(config, SectionMemory,
            "Reuse empty Unity OnGUI layout groups", true,
            "Resets untouched empty GUILayoutGroup entries in-place on EventType.Layout.",
            55);

        TrimVanillaFrameAllocs = BindAdvanced(config, SectionMemory,
            "Trim vanilla per-frame allocations", true,
            "Zero-alloc underbarrel lookup, value-type IsNullOrEmpty<char>, and frame allocation trims in ImprovementController, AmbientLight, and GameWorld.",
            50);

        // Section 6: Menu and UI Performance
        EnableMenuAndUiOpt = BindStandard(config, SectionMenuUi,
            "Enable menu and UI optimizations", true,
            "Master switch for menu, stash, trader, flea, and inventory stutter and allocation fixes.",
            100);

        FastMongoIdParse = BindAdvanced(config, SectionMenuUi,
            "Zero-alloc MongoID parsing and trader category lookup", true,
            "Inline hex parsing for MongoID strings, hoisted ItemTemplate.IsChildOf parse, and cached HashSet lookup for trader handbook categories.",
            90);

        FastItemDeserializer = BindAdvanced(config, SectionMenuUi,
            "Reuse JSON serializers in item deserialization", true,
            "Direct JObject property traversal, cached JsonProperty maps, and re-entrancy-safe TLS JsonSerializer reuse.",
            85);

        FastWishlistEvents = BindAdvanced(config, SectionMenuUi,
            "O(1) wishlist event subscriptions", true,
            "Replaces O(N) multicast delegate rebuilds on WishlistManager events with array-backed O(1) subscriber hubs.",
            80);

        FastHandbookLookup = BindAdvanced(config, SectionMenuUi,
            "Cache handbook IsChildOf lookups", true,
            "Allocation-free parent walk and per-snapshot miss cache on BaseHandbook<HandbookNode>.IsChildOf (Mono gshared safe).",
            75);

        FastFilterPanel = BindAdvanced(config, SectionMenuUi,
            "Optimize inventory and trader filter panels", true,
            "Cached type-assignability lookups, zero-alloc FilterPanel register/unregister, O(1) HandbookFilterPanel tab index, and redundant SetInteractable guards.",
            70);

        TrimTradingItemViewRebuilds = BindAdvanced(config, SectionMenuUi,
            "Trim redundant trader and wishlist UI rebuilds", true,
            "Single-pass transparency/visibility updates, zero-alloc container scans, and unchanged-state SetActive/CanvasGroup/TMP guards.",
            65);

        FastCompoundExtraSize = BindAdvanced(config, SectionMenuUi,
            "Zero-alloc container extra-size traversal", true,
            "Re-entrancy-safe TLS list traversal replacing CompoundItem.CalculateExtraSize stack and Slot.Items iterator allocations (compatible with Foldables).",
            60);

        FastUiBindableEvents = BindAdvanced(config, SectionMenuUi,
            "O(1) UI and inventory bindable events", true,
            "Replaces O(N) multicast delegate array copies on BindableEvent, UICanvasScalerController.OnResolutionChanged, ItemController.ExamineEvent, SelectionContextWrapper.OnItemSelected, and ItemContext.OnDisposed.",
            55);

        // Section 7: Diagnostics and A/B
        DisableAllFixes = BindStandard(config, SectionDiagnostics,
            "Disable all fixes (A/B test)", false,
            "Temporarily disables every fix for clean A/B benchmarking (except hidden menu-video pause). Always resets to false on game startup.",
            100);

        DetailedPatchLogging = BindAdvanced(config, SectionDiagnostics,
            "Log detailed patch status", false,
            "Logs detailed native cave addresses, PDB verification details, and subsystem diagnostics to BepInEx LogOutput.log.",
            90);
    }

    private static ConfigEntry<T> BindStandard<T>(
        ConfigFile config,
        string section,
        string key,
        T defaultValue,
        string description,
        int order,
        AcceptableValueBase? acceptableValues = null)
    {
        return config.Bind(
            section,
            key,
            defaultValue,
            new ConfigDescription(
                description,
                acceptableValues,
                new ConfigurationManagerAttributes { Order = order, IsAdvanced = false }));
    }

    private static ConfigEntry<T> BindAdvanced<T>(
        ConfigFile config,
        string section,
        string key,
        T defaultValue,
        string description,
        int order,
        AcceptableValueBase? acceptableValues = null)
    {
        return config.Bind(
            section,
            key,
            defaultValue,
            new ConfigDescription(
                description,
                acceptableValues,
                new ConfigurationManagerAttributes { Order = order, IsAdvanced = true }));
    }
}
