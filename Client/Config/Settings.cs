using System;
using System.ComponentModel;
using BepInEx.Configuration;
using EngineFixes.Systems;
using Unity.Jobs.LowLevel.Unsafe;

namespace EngineFixes.Config;

public enum OpaqueSortTarget
{
    [Description("CPU")]
    CPU = 0,

    [Description("GPU")]
    GPU = 1,
}

public enum LoadingPriorityMode
{
    [Description("Vanilla")]
    Vanilla = 0,

    [Description("Normal (map only)")]
    NormalMapOnly = 1,

    [Description("Normal (map and loot)")]
    NormalMapAndLoot = 2,

    [Description("High (map only)")]
    HighMapOnly = 3,

    [Description("High (map and loot)")]
    HighMapAndLoot = 4,
}

public enum SoundClipLoadingMode
{
    [Description("Vanilla")]
    Vanilla = 0,

    [Description("Background")]
    Background = 1,

    [Description("Background and weapon preload")]
    BackgroundAndWeaponPreload = 2,
}

public enum DistantShadowMaskResolution
{
    Quarter = 0,
    Half = 1,
    Full = 2,
}

internal static class Settings
{
    public const string SectionNative = "1. Engine Core Optimizations";
    public const string SectionCulling = "2. Visibility, Lighting, and Shadows";
    public const string SectionRendering = "3. Graphics, Textures, and Raid Fixes";
    public const string SectionPhysics = "4. Physics and Movement";
    public const string SectionMemory = "5. Memory and Stutter Reduction";
    public const string SectionMenuUi = "6. Menu and UI Performance";
    public const string SectionDiagnostics = "7. Troubleshooting and Benchmarks";
    public const string SectionLoading = "8. Raid Loading and Bot Spawns";
    public const string SectionExperimental = "9. Experimental (Bot Perf Pass)";

    // Section 1: Engine Core Optimizations
    public static ConfigEntry<bool> EnableNativePatches = null!;
    public static ConfigEntry<int> JobWorkerThreads = null!;
    public static ConfigEntry<bool> FastMonoTypeHash = null!;
    public static ConfigEntry<bool> FastMonoWriteBarriers = null!;
    public static ConfigEntry<bool> FastMonoHashtableLookup = null!;
    public static ConfigEntry<bool> SkipMonoCoopGcStubs = null!;
    public static ConfigEntry<bool> FastUnityCoreLoops = null!;
    public static ConfigEntry<bool> FastUnityLodLoopV2 = null!;
    public static ConfigEntry<bool> FastUnityShaderProps = null!;
    public static ConfigEntry<bool> FastUnityLightLoops = null!;
    public static ConfigEntry<bool> FastUnityUiPass = null!;
    public static ConfigEntry<bool> FastUnityJobWait = null!;
    public static ConfigEntry<bool> FastUnityMipStreaming = null!;
    public static ConfigEntry<int> JobWaitSpinUs = null!;
    public static ConfigEntry<int> JobWorkerSpinUs = null!;

    // Section 2: Visibility, Lighting, and Shadows
    public static ConfigEntry<bool> EnableCullingAndShadows = null!;
    public static ConfigEntry<CullerWarmupMode> CullerWarmupMode = null!;
    public static ConfigEntry<bool> StaticLodCull = null!;
    public static ConfigEntry<bool> OptimizeCullingManager = null!;
    public static ConfigEntry<bool> OptimizeLightSystems = null!;
    public static ConfigEntry<bool> CullShadowProxies = null!;
    public static ConfigEntry<float> ShadowProxyMinSize = null!;
    public static ConfigEntry<bool> FixStreetsGlassCulling = null!;
    public static ConfigEntry<bool> PauseIdleDistantShadows = null!;
    public static ConfigEntry<float> DistantShadowMoveMeters = null!;
    public static ConfigEntry<float> DistantShadowSunDeg = null!;
    public static ConfigEntry<bool> FixDistantShadowResolution = null!;
    public static ConfigEntry<DistantShadowMaskResolution> DistantShadowResolution = null!;
    public static ConfigEntry<bool> AdjustDistantShadowFilterSamples = null!;
    public static ConfigEntry<int> DistantShadowQuarterSamples = null!;
    public static ConfigEntry<int> DistantShadowHalfSamples = null!;
    public static ConfigEntry<int> DistantShadowFullSamples = null!;

    // Section 3: Graphics, Textures, and Raid Fixes
    public static ConfigEntry<bool> EnableRenderingAndRaidFixes = null!;
    public static ConfigEntry<bool> PauseHiddenMenuVideos = null!;
    public static ConfigEntry<bool> FixAmbientAndSpawnLeaks = null!;
    public static ConfigEntry<bool> TrimIdleGpuPasses = null!;
    public static ConfigEntry<int> PrismExposureResolutionPercent = null!;
    public static ConfigEntry<int> UltimateBloomInputScalePercent = null!;
    public static ConfigEntry<bool> FixOpticScopeRendering = null!;
    public static ConfigEntry<bool> FastOpticDepthPrepass = null!;
    public static ConfigEntry<bool> OptimizeVolumetricLights = null!;
    public static ConfigEntry<bool> FixMipStreaming = null!;
    public static ConfigEntry<bool> MipStreamingUseDxgiBudget = null!;
    public static ConfigEntry<int> MipStreamingVramBudgetPercent = null!;
    public static ConfigEntry<int> MipStreamingMemoryBudgetMb = null!;
    public static ConfigEntry<int> MipStreamingRenderersPerFrame = null!;
    public static ConfigEntry<int> MipStreamingUploadTimeSliceMs = null!;
    public static ConfigEntry<int> MipStreamingUploadBufferMb = null!;
    public static ConfigEntry<int> MipStreamingMaxIoRequests = null!;
    public static ConfigEntry<bool> MipStreamingRetainUnusedMips = null!;
    public static ConfigEntry<bool> ProtectFirstPersonWeaponMips = null!;
    public static ConfigEntry<bool> FixGpuDrivenMipStreaming = null!;
    public static ConfigEntry<float> MainCameraMipBiasOffset = null!;
    public static ConfigEntry<float> OpticCameraMipBiasOffset = null!;
    public static ConfigEntry<OpaqueSortTarget> SortOpaqueByMaterial = null!;
    public static ConfigEntry<bool> DisableOtherMuzzleShadows = null!;
    public static ConfigEntry<bool> CacheCloudCommandBuffers = null!;
    public static ConfigEntry<bool> FixDecalArraysAndIconRenders = null!;
    public static ConfigEntry<bool> MipLimitFromTextureQuality = null!;
    public static ConfigEntry<bool> MarkItemTexturesStreamable = null!;

    // Section 4: Physics and Movement
    public static ConfigEntry<bool> EnablePhysicsAndMovement = null!;
    public static ConfigEntry<bool> CapRaidPhysics60Hz = null!;
    public static ConfigEntry<bool> FinerPhysicsBroadphase = null!;
    public static ConfigEntry<bool> SkipUnusedHitTriggers = null!;
    public static ConfigEntry<bool> FixVaultingRaycasts = null!;
    public static ConfigEntry<int> AutoVaultScanHz = null!;
    public static ConfigEntry<bool> OptimizeCombatPhysics = null!;
    public static ConfigEntry<float> ShellPhysicsMaxDistance = null!;
    public static ConfigEntry<bool> ReleaseParkedBtrPhysics = null!;
    public static ConfigEntry<bool> SkipBtrSuspension = null!;
    public static ConfigEntry<bool> ReleaseIdleTripwires = null!;
    public static ConfigEntry<bool> KeepTransformSyncAfterDeath = null!;
    public static ConfigEntry<bool> SmoothViewmodelSway = null!;

    // Section 5: Memory and Stutter Reduction
    public static ConfigEntry<bool> EnableMemoryAndAllocOpt = null!;
    public static ConfigEntry<bool> PauseRaidGc = null!;
    public static ConfigEntry<bool> PrewarmJitMethods = null!;
    public static ConfigEntry<bool> RecordJitMethods = null!;
    public static ConfigEntry<float> JitPrewarmBudgetMs = null!;
    public static ConfigEntry<int> RaidGcHeadroomGb = null!;
    public static ConfigEntry<bool> CoordinateInventoryGc = null!;
    public static ConfigEntry<int> InventoryGcMinGrowthMb = null!;
    public static ConfigEntry<int> InventoryGcCooldownSec = null!;
    public static ConfigEntry<bool> ReuseTlsBuffers = null!;
    public static ConfigEntry<bool> ReuseEmptyGuiLayout = null!;
    public static ConfigEntry<bool> CoalesceAsyncLogTimers = null!;
    public static ConfigEntry<bool> TrimVanillaFrameAllocs = null!;
    public static ConfigEntry<bool> FixAssetPoolLeaks = null!;
    public static ConfigEntry<bool> FlushItemPoolsOnRaidExit = null!;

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

    // Section 7: Troubleshooting and Benchmarks
    public static ConfigEntry<bool> DisableAllFixes = null!;
    public static ConfigEntry<bool> DetailedPatchLogging = null!;

    // Section 8: Raid Loading and Bot Spawns
    public static ConfigEntry<bool> EnableLoadingAndSpawnOpt = null!;
    public static ConfigEntry<float> RaidJobSchedulerBudgetMs = null!;
    public static ConfigEntry<LoadingPriorityMode> LoadingPriority = null!;
    public static ConfigEntry<int> LoadingFrameLimit = null!;
    public static ConfigEntry<int> ExtraSceneLoadsInFlight = null!;
    public static ConfigEntry<bool> ParallelSceneLoading = null!;
    public static ConfigEntry<bool> SkipRedundantLoadingWork = null!;
    public static ConfigEntry<bool> ReuseUnchangedItemDatabase = null!;
    public static ConfigEntry<bool> SinglePassMemoryCleanup = null!;
    public static ConfigEntry<bool> RemoveBotSpawnWaits = null!;
    public static ConfigEntry<int> AudioLoadingBatchSize = null!;
    public static ConfigEntry<SoundClipLoadingMode> SoundClipLoading = null!;

    // Section 9: Experimental (Bot Perf Pass) - temporary staging section for A/B testing before promotion.
    // Permanent section targets once verified are noted above each entry in Init().
    public static ConfigEntry<bool> EnableBotPerfExperimental = null!;
    public static ConfigEntry<bool> FixBrokenIndoorTriggers = null!;
    public static ConfigEntry<bool> RecoverReplacementIndoorTriggers = null!;
    public static ConfigEntry<bool> FixPhysicsEntityLeaks = null!;
    public static ConfigEntry<bool> AllowAuditedTriggerMods = null!;
    public static ConfigEntry<bool> OptimizeBotCoverSearch = null!;
    public static ConfigEntry<bool> FixAiControllerDeadBotLeak = null!;
    public static ConfigEntry<bool> SkipDeadMovementRaycast = null!;
    public static ConfigEntry<bool> OptimizeMuzzleUpdates = null!;
    public static ConfigEntry<bool> SkipThirdPersonFovCoroutines = null!;
    public static ConfigEntry<bool> OptimizeBotAndQuestAllocs = null!;
    public static ConfigEntry<bool> OptimizeStationaryTriggerSearch = null!;
    public static ConfigEntry<bool> FastUnityPlayableTraversal = null!;
    public static ConfigEntry<bool> FastUnityPhysxShapeChange = null!;
    public static ConfigEntry<bool> FastUnityStackAllocator = null!;
    public static ConfigEntry<bool> FastUnityAnimatorBehaviours = null!;
    public static ConfigEntry<bool> FastUnityIcalls = null!;
    public static ConfigEntry<bool> FastMonoArrayAndCopy = null!;
    public static ConfigEntry<bool> OptimizeCombatLoops = null!;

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

        // =====================================================================
        // Section 1: Engine Core Optimizations
        // =====================================================================

        EnableNativePatches = BindStandard(config, SectionNative,
            "Enable core engine speedups", true,
            "Master switch for low-level CPU speedups inside the game's core engine files (UnityPlayer and Mono). These replace slow, repetitive engine loops with fast modern CPU instructions (AVX2/SSE2) and remove wasted checks.\n"
            + "Impact: CPU (big FPS gain in raids and menus, especially on Streets and Lighthouse).\n"
            + "Safety: Very high. Exact game build and bytes are verified before applying, and patches are skipped safely if anything does not match. Zero visual or gameplay changes.\n"
            + "Default: ON (vanilla has none of these patches). Recommended: Keep ON unless troubleshooting a crash.",
            100);

        JobWorkerThreads = BindStandard(config, SectionNative,
            "Background CPU worker threads (0 for auto, best for most PCs)", 0,
            "Sets how many background CPU threads Unity uses for parallel work like visibility checks, lighting, and preparing objects to draw. By default (0), Unity chooses automatically (usually logical threads minus 1, capped internally).\n"
            + "Impact: CPU (affects raid FPS and frame pacing).\n"
            + "What to know: Too few threads starves background work; too many can cause contention on dual-CCD X3D CPUs, Intel hybrid P+E CPUs, or when running bots locally. Good starting points if tuning: 6-7 on 8C/16T, 6-8 on 16C dual-CCD X3D (keeps workers on CCD0), or P-cores minus 1-2 (e.g. 6-7) on Intel hybrid CPUs; 0 is already close to optimal on most PCs.\n"
            + "Safety: High (live-switchable). Default: 0 (auto). Recommended: Leave at 0 unless benchmarking your CPU.",
            90, new AcceptableValueRange<int>(0, maxWorkers));

        FastMonoTypeHash = BindAdvanced(config, SectionNative,
            "Speed up script reflection type lookup", true,
            "When the game or mods inspect script types during startup and gameplay, the scripting runtime stores every loaded type in a single lookup table whose hash function groups hundreds of unrelated generic types into the same bucket, and Harmony's AccessTools.TypeByName re-scans every loaded assembly from scratch on repeated calls or misses.\n"
            + "What it changes: Replaces the runtime table's hash function with a balanced spread in place and caches AccessTools.TypeByName lookups per assembly-load generation. The companion preloader applies both before other mods start.\n"
            + "Impact: Startup + CPU (cuts tens of seconds from cold boot and eliminates repeated mod reflection stalls).\n"
            + "Safety: Lossless (identical type identity and dynamic-assembly visibility, live-switchable). Default: ON. Recommended: Keep ON.",
            85);

        FastMonoWriteBarriers = BindAdvanced(config, SectionNative,
            "Speed up script memory tracking", true,
            "Millions of times per second, whenever game code links one piece of data to another, the scripting runtime marks that memory region for later cleanup using a slow CPU-wide lock - even when it is already marked.\n"
            + "What it changes: Checks whether the region is already marked before locking, and removes dead checks that never trigger in this engine build.\n"
            + "Impact: CPU (noticeable main CPU thread speedup everywhere, especially in heavy raids and menus).\n"
            + "Safety: Lossless (identical memory tracking behavior). Default: ON. Recommended: Keep ON.",
            80);

        FastMonoHashtableLookup = BindAdvanced(config, SectionNative,
            "Speed up script runtime method and table lookups", true,
            "Every time the game engine calls into a managed C# script (Update, OnPreCull, physics, animation, and UI callbacks), the scripting runtime looks up the method wrapper in a concurrent hash table guarded by six heavy CPU-wide memory fences.\n"
            + "What it changes: Removes five redundant read fences on x86-64 while keeping full thread-safety barriers, inlines the hash and hazard-pointer lookup, and adds a small main-thread L1 cache for repeated engine-to-script calls.\n"
            + "Impact: CPU (steady main-thread and worker-thread speedup across raids and menus).\n"
            + "Safety: Lossless on x86-64 (exact lock-free semantics, live-switchable). Default: ON. Recommended: Keep ON.",
            78);

        SkipMonoCoopGcStubs = BindAdvanced(config, SectionNative,
            "Skip unused script thread checks", true,
            "The game's scripting runtime runs four safety-checkpoint functions repeatedly on every thread for a thread-pausing feature that this Windows version of the game does not even use.\n"
            + "What it changes: Makes those four empty checks return immediately instead of burning CPU cycles.\n"
            + "Impact: CPU (small steady speedup across raids and menus).\n"
            + "Safety: Lossless (these functions always did nothing on this engine configuration). Default: ON. Recommended: Keep ON.",
            75);

        FastUnityCoreLoops = BindAdvanced(config, SectionNative,
            "Speed up engine visibility and AI obstacle loops", true,
            "Accelerates several hot Unity engine loops: scanning which objects became visible/hidden, checking animation scripts without thread locks, reading light counts directly, and skipping stationary AI pathing obstacles that have not moved.\n"
            + "Why it was patched: On big maps, Unity re-measures thousands of unmoving doors and obstacles every single frame.\n"
            + "Impact: CPU (strong raid FPS gain, especially on maps with many doors and props).\n"
            + "Safety: Lossless (moving obstacles and doors still update immediately). Default: ON. Recommended: Keep ON.",
            70);

        FastUnityLodLoopV2 = BindAdvanced(config, SectionNative,
            "Speed up object detail distance math", true,
            "To pick whether a building or prop shows high, medium, or low detail (LOD), Unity calculates exact square-root distances to tens of thousands of objects every frame, even objects that are hidden or turned off.\n"
            + "What it changes: Uses fast CPU vector math to skip hidden groups in bulk and avoids slow square-root calculations.\n"
            + "Impact: CPU (large main CPU thread FPS boost on dense maps like Streets, especially when scoped).\n"
            + "Safety: Lossless (produces the exact same detail levels as vanilla). Default: ON. Recommended: Keep ON.",
            65);

        FastUnityShaderProps = BindAdvanced(config, SectionNative,
            "Speed up material and shader lookups", true,
            "When preparing every visible surface to draw, Unity searches through material property lists one by one and reads packed numbers in a way that stalls modern CPUs.\n"
            + "What it changes: Searches property lists 8 at a time with AVX2/SSE2 and fixes the CPU memory stalls.\n"
            + "Impact: CPU (speeds up both the rendering thread and background CPU threads across all maps).\n"
            + "Safety: Lossless (zero visual difference). Default: ON. Recommended: Keep ON.",
            60);

        FastUnityLightLoops = BindAdvanced(config, SectionNative,
            "Speed up active light scanning", true,
            "Before drawing each frame, Unity repeatedly re-checks every light on the map to see which ones are active and whether they moved, even bolted-down streetlamps.\n"
            + "What it changes: Scans light lists 4 at a time and avoids duplicate position checks within the same frame.\n"
            + "Impact: CPU (helps most on maps with lots of lamps and interior lights like Streets and Interchange).\n"
            + "Safety: Lossless (identical lighting). Default: ON. Recommended: Keep ON.",
            55);

        FastUnityUiPass = BindAdvanced(config, SectionNative,
            "Stop unnecessary HUD layout rebuilds", true,
            "Whenever any HUD or menu element refreshes, Unity often marks its position as changed even when it stayed in the exact same spot, triggering full multi-pass UI layout recalculations.\n"
            + "What it changes: Checks whether a UI element actually moved before marking it for redraw, and removes redundant layout passes.\n"
            + "Impact: CPU (smoother raids with HUD active and snappier menus/inventory).\n"
            + "Safety: Lossless (UI looks and behaves identically). Default: ON. Recommended: Keep ON.",
            50);

        FastUnityJobWait = BindAdvanced(config, SectionNative,
            "Cache engine thread wait timer", true,
            "Every time the main game thread waits briefly for background work to finish, Unity re-reads its boot.config file and parses text from scratch just to look up a wait-time setting that does not exist (burning 4-8% of main CPU thread time), and runs redundant job-queue fences.\n"
            + "What it changes: Reads the wait duration once at startup, adds CPU pause backoff, skips redundant work-stealing fences on x86-64, and fast-paths empty job lanes.\n"
            + "Impact: CPU (steady FPS boost everywhere in raids).\n"
            + "Safety: Lossless on x86-64 (keeps Unity's exact wait timing; turn OFF only if troubleshooting on an ARM64 emulator). Default: ON. Recommended: Keep ON.",
            45);

        FastUnityMipStreaming = BindAdvanced(config, SectionNative,
            "Speed up texture streaming distance and combine loops", true,
            "Fixes Unity's native texture-distance overwrite bug (where distant bots stole texture priority from your held weapon) and replaces Unity's slow texture-streaming combine loop with a cache-tiled AVX2/SSE2 kernel.\n"
            + "What to know: Only active when both this setting and Fix and modernize Texture MipStreaming are ON and MIP Streaming is enabled in game Graphics settings. Toggle OFF to isolate native MipStreaming caves while keeping managed MipStreaming fixes active.\n"
            + "Impact: CPU (large reduction in background job-worker CPU while MipStreaming is ON) + prevents weapon texture blur under VRAM pressure.\n"
            + "Safety: Lossless (exact IEEE-754 parity with vanilla). Default: ON. Recommended: Keep ON.",
            42);

        JobWaitSpinUs = BindAdvanced(config, SectionNative,
            "Thread wait spin time in microseconds (negative for default)", -1,
            "Controls how long the main CPU thread stays awake helping finish short background jobs before sleeping. Vanilla Unity default is 500 microseconds (0.5 ms); -1 uses this default and 0 sleeps immediately.\n"
            + "Impact: CPU (frame pacing and rendering wait time).\n"
            + "What to know: Testing showed 500 microseconds is fastest on 6+ core CPUs because the main thread helps finish render jobs instead of waiting for OS wakeups. On 4-core CPUs/laptops running a local SPT server, lowering to 0-50 microseconds can prevent the main thread spin from starving worker threads.\n"
            + "Safety: High (live-switchable). Default: -1 (500 microseconds). Recommended: Leave at -1 (or 0-50 on 4-core CPUs).",
            40, new AcceptableValueRange<int>(-1, 1000));

        JobWorkerSpinUs = BindAdvanced(config, SectionNative,
            "Background worker idle spin time in microseconds (-1 for auto, 0 for off)", -1,
            "Controls how long Unity background job workers briefly pause-wait between bursts of raid rendering work before sleeping in the OS kernel (which adds 15-30 us wakeup latency per burst).\n"
            + "Auto (-1): Off (0 us) on 4-8 logical thread CPUs (never starves 4-core laptops or handhelds), 50 us on 6C/12T CPUs, and 75 us on 8C/16T+ CPUs. Automatically forced to 0 outside raids, when Alt-Tabbed out of the game, or on FIKA Headless.\n"
            + "Impact: CPU frame pacing and job wakeup latency during raids.\n"
            + "Safety: High (live-switchable, bounded hardware timestamp counter, deadlock-free). Default: -1 (auto). Recommended: Leave at -1 (or 0 on laptops to save battery/heat).",
            38, new AcceptableValueRange<int>(-1, 250));

        // =====================================================================
        // Section 2: Visibility, Lighting, and Shadows
        // =====================================================================

        EnableCullingAndShadows = BindStandard(config, SectionCulling,
            "Enable visibility, lighting, and shadow optimizations", true,
            "Master switch for skipping wasted CPU and GPU work on distant, hidden, or out-of-range props, lights, and shadows.\n"
            + "Why it was patched: On large maps like Streets, the game scans over 100,000 objects and 160,000 shadow meshes every frame even when they are behind you or far past your shadow distance.\n"
            + "Impact: CPU + GPU (one of the biggest FPS gains in the mod, especially when aiming through magnified scopes).\n"
            + "Safety: High (nearby visuals, shadows, and zoomed scopes stay intact). Default: ON. Recommended: Keep ON.",
            100);

        CullerWarmupMode = BindStandard(config, SectionCulling,
            "Raid-start optimization aggressiveness (initial deliberate lags)", Systems.CullerWarmupMode.Aggressive,
            "Controls how aggressively EngineFixes pre-caches its one-time distant detail and shadow optimizations right after spawning into a raid.\n"
            + "Aggressive (default): Front-loads pre-caching into the first ~5-8 seconds of the raid (2 s delay, 5 ms build slices, denser initial shadow pass) so full FPS kicks in before you leave spawn; automatically drops to smooth pacing for the rest of the raid.\n"
            + "Balanced: Spreads pre-caching over ~9-14 seconds (5 s delay, 2.5 ms slices) for gentler spawn frames.\n"
            + "Smooth: Delays pre-caching to 8 s with very light 1.5 ms slices (~15-24 s settle) if you want the smoothest possible first few seconds on maps like Factory.\n"
            + "Impact: Only affects the one-time raid-start pre-cache; steady-state raid FPS is identical across all modes.\n"
            + "Safety: Lossless. Default: Aggressive. Recommended: Aggressive (or Smooth for instant-spawn Factory runs).",
            95);

        StaticLodCull = BindAdvanced(config, SectionCulling,
            "Skip detail updates for distant and off-screen objects", true,
            "Organizes static map objects (buildings, cars, furniture) into a map grid and tells Unity to skip per-frame detail checks for objects behind you or far past your view/shadow range.\n"
            + "What it changes: Only updates detail levels for objects that can actually be seen on screen, cast visible shadows, or appear inside a zoomed scope.\n"
            + "Impact: CPU (major FPS boost on large maps, especially while scoped).\n"
            + "Safety: High (no pop-in on visible objects; respects zoomed scopes). Default: ON. Recommended: Keep ON.",
            90);

        OptimizeCullingManager = BindAdvanced(config, SectionCulling,
            "Speed up visibility and light range checks", true,
            "Rewrites the game's internal visibility manager so it only processes objects that actually changed state instead of scanning the full list every frame, and spreads distant light range checks cleanly across frames.\n"
            + "Impact: CPU (reduces frame spikes when turning the camera or moving between indoor and outdoor areas).\n"
            + "Safety: High (no visual loss; nearby objects update immediately). Default: ON. Recommended: Keep ON.",
            80);

        OptimizeLightSystems = BindAdvanced(config, SectionCulling,
            "Speed up map light and lamp updates", true,
            "Replaces slow per-frame scanning of every map light and breakable lamp with fast lists that skip lights nothing changed on.\n"
            + "Impact: CPU (most noticeable on indoor/urban maps with hundreds of lights like Streets, Interchange, and Labs).\n"
            + "Safety: Lossless (all lamps, switches, and shootable lights work normally). Default: ON. Recommended: Keep ON.",
            70);

        CullShadowProxies = BindAdvanced(config, SectionCulling,
            "Skip out-of-range hidden shadow meshes", true,
            "Maps contain over 160,000 invisible helper meshes whose only job is casting shadows. Vanilla checks almost all of them every frame, even ones hundreds of meters beyond your Shadows Visibility distance or on unused layers.\n"
            + "What it changes: Disables shadow-only helper meshes while they are outside your shadow distance (or on unused layers) and re-enables them smoothly before you get close.\n"
            + "Impact: CPU + GPU (big drop in shadow draw work, especially on High/Ultra shadows and while scoped).\n"
            + "Safety: High (visible shadows inside your shadow distance stay intact). Default: ON. Recommended: Keep ON.",
            60);

        ShadowProxyMinSize = BindAdvanced(config, SectionCulling,
            "Skip tiny shadow helper meshes below (meters)", 0.5f,
            "Hides very small static shadow-only helper meshes whose largest dimension (bounds size / diameter) is smaller than this value in meters. Vanilla default is 0 (every tiny helper mesh casts a shadow).\n"
            + "Impact: CPU + GPU (cuts extra shadow work from tiny street clutter).\n"
            + "What to know: At 0.5 m, real objects still cast their normal shadows; only tiny invisible shadow-only helper boxes are skipped. Set to 0 if you want 100% vanilla shadow accuracy on small clutter.\n"
            + "Safety: High (tiny visual trade-off on small clutter shadows). Default: 0.5 m. Recommended: 0.5 m (or 0 for purists).",
            55, new AcceptableValueRange<float>(0f, 1.5f));

        FixStreetsGlassCulling = BindAdvanced(config, SectionCulling,
            "Fix omitted Streets glass culling", true,
            "Only active on Streets. Makes omitted building and vehicle glass follow native visibility culling of enclosing frames and building sections instead of drawing thousands of occluded window panes every frame.\n"
            + "What to know: Inactive on all other maps, preserves broken windows and FogSix glass, and automatically yields when WindowsManager or FuckThisCulling Hi-Z culling is active.\n"
            + "Impact: CPU + GPU (cuts hundreds of wasted glass draw calls on Streets).\n"
            + "Safety: High (live-switchable; restores normal glass rendering when OFF). Default: ON. Recommended: Keep ON.",
            52);

        PauseIdleDistantShadows = BindAdvanced(config, SectionCulling,
            "Pause distant terrain shadow redraws when still", true,
            "For very far buildings and hills beyond normal shadow range, the game continuously re-renders ~68,000 objects onto a huge 4K distant shadow texture in a loop even when you are standing still and the sun has barely moved.\n"
            + "What it changes: Once initial warmup finishes, pauses those distant shadow rebuilds until you walk far enough or the sun shifts enough to matter.\n"
            + "Impact: CPU + GPU (removes periodic background frame-time spikes on outdoor maps).\n"
            + "Safety: High (far horizon shadows refresh cleanly as you move or time passes). Default: ON. Recommended: Keep ON.",
            50);

        DistantShadowMoveMeters = BindAdvanced(config, SectionCulling,
            "Distant shadow redraw travel distance (meters)", 120f,
            "How far you must walk (in meters) before paused distant horizon shadows refresh. Only used when Pause distant terrain shadow redraws is ON.\n"
            + "Impact: CPU + GPU (higher = fewer background rebuilds; lower = more frequent distant shadow updates).\n"
            + "What to know: This only affects very far background shadows, never close or medium shadows around you.\n"
            + "Safety: High. Default: 120 m. Recommended: Leave at 120 m (lower to 50-80 m if you ever notice distant horizon shadows lag behind).",
            45, new AcceptableValueRange<float>(10f, 400f));

        DistantShadowSunDeg = BindAdvanced(config, SectionCulling,
            "Distant shadow redraw sun movement (degrees)", 2.0f,
            "How many degrees the sun must move across the sky before paused distant horizon shadows refresh. Only used when Pause distant terrain shadow redraws is ON.\n"
            + "Impact: CPU + GPU (higher = fewer rebuilds; lower = smoother long-range shadow movement at sunrise/sunset).\n"
            + "Safety: High. Default: 2.0 deg. Recommended: Leave at 2.0 deg.",
            40, new AcceptableValueRange<float>(0.1f, 5.0f));

        FixDistantShadowResolution = BindAdvanced(config, SectionCulling,
            "Improve distant shadow mask resolution and filtering", true,
            "Fixes blurry, shimmering vanilla quarter-resolution distant shadows by raising mask resolution (default Half) while pairing it with a stratified shadow filter to keep GPU cost low.\n"
            + "What to know: Off restores the game's original distant shadow resolution and native 25-tap filter live.\n"
            + "Impact: Visual clarity + balanced GPU cost (small impact at default Half / 12 samples).\n"
            + "Safety: High (live-switchable; Direct3D 11). Default: ON. Recommended: Keep ON.",
            38);

        DistantShadowResolution = BindAdvanced(config, SectionCulling,
            "Distant shadow mask resolution", DistantShadowMaskResolution.Half,
            "Screen-space mask resolution used when Improve distant shadow mask resolution and filtering is ON. Higher resolutions sharpen distant shadow edges; lower resolutions look softer and cost less GPU time.\n"
            + "Impact: GPU vs distant shadow sharpness.\n"
            + "Safety: High (live-switchable). Default: Half.",
            37);

        AdjustDistantShadowFilterSamples = BindAdvanced(config, SectionCulling,
            "Adjust distant shadow filter samples", true,
            "Uses the per-resolution stratified PCF sample counts below instead of vanilla's fixed 25-tap grid whenever Improve distant shadow mask resolution and filtering is ON. Off restores native 25-tap filtering.\n"
            + "Impact: GPU (offsets the extra pixels of Half/Full distant shadow masks).\n"
            + "Safety: High (live-switchable; 25 samples always runs exact native draw). Default: ON.",
            36);

        DistantShadowQuarterSamples = BindAdvanced(config, SectionCulling,
            "Distant shadow quarter-res filter samples", 25,
            "Stratified filter samples per shadow map at Quarter resolution (25 uses exact native filtering).\n"
            + "Impact: GPU vs shadow edge smoothness. Default: 25.",
            35, new AcceptableValueRange<int>(1, 25));

        DistantShadowHalfSamples = BindAdvanced(config, SectionCulling,
            "Distant shadow half-res filter samples", 12,
            "Stratified filter samples per shadow map at Half resolution (25 uses exact native filtering).\n"
            + "Impact: GPU vs shadow edge smoothness. Default: 12.",
            34, new AcceptableValueRange<int>(1, 25));

        DistantShadowFullSamples = BindAdvanced(config, SectionCulling,
            "Distant shadow full-res filter samples", 8,
            "Stratified filter samples per shadow map at Full resolution (25 uses exact native filtering).\n"
            + "Impact: GPU vs shadow edge smoothness. Default: 8.",
            33, new AcceptableValueRange<int>(1, 25));

        // =====================================================================
        // Section 3: Graphics, Textures, and Raid Fixes
        // =====================================================================

        EnableRenderingAndRaidFixes = BindStandard(config, SectionRendering,
            "Enable graphics and raid bug fixes", true,
            "Master switch for graphics bug fixes, wasted GPU effect skips, memory leak fixes, and the Texture MipStreaming overhaul.\n"
            + "Impact: CPU + GPU + VRAM (fewer wasted graphics passes, cleaner thermal/scope rendering, and fixed texture streaming when enabled).\n"
            + "Safety: High (lossless bug fixes; MipStreaming fixes stay completely inactive if MipStreaming is OFF in the game's Graphics menu).\n"
            + "Default: ON. Recommended: Keep ON.",
            100);

        PauseHiddenMenuVideos = BindAdvanced(config, SectionRendering,
            "Pause hidden main-menu background videos in raid", true,
            "The animated main-menu background video stays silently loaded and decoding in the background even while you are in a raid.\n"
            + "What it changes: Pauses hidden menu video players during raids and resumes them when you return to the menu.\n"
            + "Impact: CPU + GPU video decoder (small free savings during raids).\n"
            + "Safety: Lossless (zero effect on gameplay or menus). Default: ON. Recommended: Keep ON.",
            90);

        FixAmbientAndSpawnLeaks = BindAdvanced(config, SectionRendering,
            "Skip off-screen ambient lighting and fix raid leaks", true,
            "Fixes vanilla raid and Hideout bugs: skips ambient lighting work on cameras that are not actually drawing, prevents bot visual data from leaking memory, cleans up stale spawn delay timers, stops landed airdrops from keeping active physics bodies forever, clears post-raid airdrop/plane sync state to prevent unload crashes, blocks delayed post-death weapon swaps that leave floating guns or bot errors, and guards Hideout decal/scope warmup null-reference bugs.\n"
            + "Impact: CPU + RAM + stability (prevents post-raid crashes, floating dead-bot weapons, and log errors).\n"
            + "Safety: Lossless bug fixes. Default: ON. Recommended: Keep ON.",
            80);

        TrimIdleGpuPasses = BindAdvanced(config, SectionRendering,
            "Skip inactive screen effects and finished shadow blends", true,
            "Full-screen post-processing effects (bleeding overlay, death fade, grayscale, infection overlay, heat distortion, zero-aperture depth of field, dry rain overlays, and idle post-process blits) still run full-screen GPU copies and command buffers every frame even when their intensity is zero. Completed distant shadow transitions also kept sampling two shadow maps forever.\n"
            + "What it changes: Skips inactive fullscreen passes inside the active upscaler chain (retaining native CoC alpha for zero-aperture depth of field), detaches zero-particle distortion and empty command buffers while idle, lazily allocates Prism effects buffers only when needed, caches static decal command buffers with frustum culling, and switches distant shadows to a single lookup once a transition finishes.\n"
            + "Impact: CPU + GPU + VRAM (free frame-time and VRAM reduction with zero visual difference).\n"
            + "Safety: Lossless (effects turn on immediately the instant you bleed, rain starts, overheat, etc.). Default: ON. Recommended: Keep ON.",
            70);

        PrismExposureResolutionPercent = BindAdvanced(config, SectionRendering,
            "Prism auto exposure resolution (percent)", 66,
            "Side length of Prism's square auto-exposure sampling grid as a percentage of the game's original half-width grid (at 4K: 100 = 1920x1920, 66 = 1267x1267, 50 = 960x960).\n"
            + "What to know: Scene sharpness and tone-mapping resolution are completely unchanged; 100 retains exact native behavior.\n"
            + "Impact: GPU (reduces auto-exposure downsample pixel work by ~56% at 66%).\n"
            + "Safety: High (live-switchable). Default: 66. Recommended: Keep at 66.",
            69, new AcceptableValueRange<int>(1, 100));
        HideRangePercent(PrismExposureResolutionPercent);

        UltimateBloomInputScalePercent = BindAdvanced(config, SectionRendering,
            "Ultimate Bloom input scale (percent)", 50,
            "Working input resolution for Ultimate Bloom as an integer percentage while keeping the final combined scene at full native resolution.\n"
            + "What to know: Lower values soften glow and flares slightly while cutting bloom GPU work by ~75% at 50%; 100 retains the exact original bloom input without a reduced copy.\n"
            + "Impact: GPU (noticeable post-processing savings at 1440p/4K).\n"
            + "Safety: High (live-switchable). Default: 50. Recommended: Keep at 50 (or 100 for exact vanilla bloom).",
            68, new AcceptableValueRange<int>(25, 100));
        HideRangePercent(UltimateBloomInputScalePercent);

        FixOpticScopeRendering = BindAdvanced(config, SectionRendering,
            "Disable hidden backup scope camera and fix black lens bug", true,
            "Fixes three vanilla magnified-scope bugs: when aiming through a non-magnified backup sight on a hybrid or canted setup, the hidden magnified picture-in-picture camera stayed enabled and kept rendering the whole map a second time off-screen; disabling a collimator sight accidentally cleared the scope lens instead of the collimator, causing intermittent black lenses; and broken scope prefabs shipped with OpticSight enabled (such as the March Tactical 1-8x24) hijacked the off-screen scope camera permanently when spawned as loose loot or on bots while spamming ScopeZoomHandler NullReferenceExceptions every frame.\n"
            + "Impact: Huge CPU + GPU gain when aiming through backup sights or when affected scopes spawn as loot, plus eliminates vanilla black-lens glitches and per-frame scope exception storms.\n"
            + "Safety: Lossless bug fixes (preserves thermal/rangefinder/camera sights like T-12W, MP-155 Ultima, and PAG-17, as well as FIKA Spectator). Default: ON. Recommended: Keep ON.",
            67);

        FastOpticDepthPrepass = BindAdvanced(config, SectionRendering,
            "Use minimal 1-pass depth prepass for magnified scopes", true,
            "When aiming through a magnified scope, the game redraws your entire weapon, hands, and all attachments with full lighting shaders into a stub pass just to fill the depth buffer for scope masking.\n"
            + "What it changes: Draws that depth mask with a minimal depth-only shader instead of full lighting shaders.\n"
            + "Impact: CPU + GPU (cuts ~100+ redundant shaded weapon draws every scoped frame with zero visual difference).\n"
            + "Safety: Lossless (live-switchable, compatible with third-party optic mods). Default: ON. Recommended: Keep ON.",
            66);

        OptimizeVolumetricLights = BindAdvanced(config, SectionRendering,
            "Skip unused light beams and fix scope lighting textures", true,
            "Fixes three volumetric light (foggy light shaft) bugs: thermal scopes turn volumetric beams off, yet the renderer still ran the full GPU pass and threw the image away; empty views with no light beams still ran blur passes; and scope cameras allocated unused textures and repeatedly destroyed/recreated shared ones.\n"
            + "Impact: GPU + CPU + VRAM (especially noticeable on thermal scopes and indoor/night maps).\n"
            + "Safety: Lossless (all visible volumetric light shafts look identical). Default: ON. Recommended: Keep ON.",
            65);

        FixMipStreaming = BindStandard(config, SectionRendering,
            "Fix and modernize Texture MipStreaming", true,
            "Overhauls the game's Texture MipStreaming system (which loads high-res textures nearby and lower-res ones far away to save massive VRAM - ~5-6 GB saved on Streets with High textures).\n"
            + "Why it was patched: Vanilla MipStreaming had a tiny 1-3.8 GB budget (causing blurry guns, scopes, and props right in front of you), evicted textures every time you turned your head, suffered a Unity engine bug where distant bots stole texture priority from your weapon, and blurred item icons and Inspect windows.\n"
            + "Important: Controlled by the game's own MIP Streaming checkbox in Graphics settings - completely dormant when OFF. When ON, EngineFixes handles budget, buffer, and disk queue automatically.\n"
            + "Impact: Massive VRAM savings + faster CPU/stutter-free streaming + crisp weapons, props, and icons.\n"
            + "Safety: High (fully reversible live; compatible with SharperItemIcons and DERP). Default: ON. Recommended: Keep ON (and turn ON MIP Streaming in game Graphics settings).",
            64);

        MipStreamingUseDxgiBudget = BindAdvanced(config, SectionRendering,
            "Automatic live MipStreaming VRAM budget (turn OFF if having Linux/overlay issues)", true,
            "Queries Windows DXGI 1.4 once per second for your live OS VRAM budget so auto-sizing adapts when other apps (browser, OBS, Discord) use VRAM and scales properly on integrated/UMA handhelds.\n"
            + "What to know: Automatically skipped whenever Manual GPU memory budget is > 0. Turn OFF if textures stay blurry or pop in on Linux/Wine/Proton/DXVK or with overlays (ReShade/RTSS/Special K) - EngineFixes will cleanly use an 80% physical VRAM ceiling instead. Live budget numbers are logged to BepInEx/LogOutput.log on activation and every 5 minutes.\n"
            + "Impact: Prevents VRAM oversubscription on Windows; zero polling overhead when OFF.\n"
            + "Safety: High (live-switchable). Default: ON. Recommended: Keep ON (turn OFF if Linux/overlay misreports VRAM).",
            63);

        MipStreamingVramBudgetPercent = BindAdvanced(config, SectionRendering,
            "MipStreaming GPU memory share (percent)", 55,
            "Sets what percentage of your GPU's VRAM is reserved for textures when Manual GPU memory budget is 0 (auto). Vanilla used tiny hardcoded map limits (1024-3850 MB) that starved modern GPUs.\n"
            + "What to know: EngineFixes automatically keeps this above textures that cannot stream (such as effects and UI) plus 1-2.5 GB of adaptive headroom (1 GB on 6-8 GB GPUs and handheld APUs, scaling up to 2.5 GB on 10-16+ GB discrete GPUs, with dormant-texture relief when live DXGI confirms free physical VRAM), capped safely from live DXGI VRAM budget (up to 88% of physical VRAM, 80% fallback, and 50% of system RAM on unified-memory APUs/handhelds) so textures stay crisp while leaving room for screen buffers, shadows, DLSS, and OS overhead. On tight 6-8 GB GPUs, lowering to 45-50% can keep more VRAM free.\n"
            + "Impact: VRAM vs texture sharpness.\n"
            + "Safety: High. Default: 55% (~8.8 GB on a 16 GB GPU, ~4.5 GB on an 8 GB GPU). Recommended: Leave at 55% (or 45-50% on 6-8 GB GPUs).",
            62, new AcceptableValueRange<int>(25, 80));

        MipStreamingMemoryBudgetMb = BindAdvanced(config, SectionRendering,
            "MipStreaming manual GPU memory budget (MB, 0 for auto)", 0,
            "Manually sets Unity's total texture memory budget in MB instead of auto-scaling from your GPU's VRAM (explicit values below 512 clamp up to 512 MB). Setting this > 0 also skips live DXGI VRAM polling.\n"
            + "What to know: Unity counts BOTH streaming and non-streaming textures inside this single budget (on Streets, non-streaming textures alone use ~5 GB). Setting this too low forces nearby props and attachments to drop to blurry low-res textures; setting it higher than ~80% of your GPU VRAM can cause stuttering.\n"
            + "Impact: VRAM vs texture sharpness.\n"
            + "Safety: High. Default: 0 (auto). Recommended: Leave at 0.",
            61, new AcceptableValueRange<int>(0, 24576));

        MipStreamingRenderersPerFrame = BindAdvanced(config, SectionRendering,
            "MipStreaming objects checked per frame", 512,
            "How many objects Unity checks texture distance for each frame while MipStreaming is active. Vanilla game default is 512.\n"
            + "Impact: CPU (runs directly on the main CPU thread and scales linearly: 512 costs ~0.25 ms/frame on Streets, while 2048 costs ~1.0 ms/frame!).\n"
            + "What to know: Static buildings never move and your held weapon is pinned at full detail anyway, so raising this hurts FPS for almost no visual gain. Lowering to 256 can save a tiny bit of CPU on older processors.\n"
            + "Safety: High. Default: 512. Recommended: Keep at 512.",
            60, new AcceptableValueRange<int>(128, 4096));

        MipStreamingUploadTimeSliceMs = BindAdvanced(config, SectionRendering,
            "MipStreaming texture upload time per frame (ms)", 4,
            "Maximum milliseconds per frame Unity may spend uploading newly streamed textures to your GPU during gameplay. Vanilla Unity default is 2 ms (raid loading boosts are kept separate).\n"
            + "Impact: CPU/GPU upload speed (only used when textures are actively streaming in, zero cost when steady).\n"
            + "What to know: 4 ms lets fast SSDs and GPUs sharpen textures twice as fast after spawning or turning quickly without noticeable hitches. Lower to 2 ms on very slow PCs or 240-360 Hz displays if you want tighter frame pacing during streaming bursts.\n"
            + "Safety: High. Default: 4 ms. Recommended: Keep at 4 ms (or 2 ms for 240+ Hz pacing).",
            59, new AcceptableValueRange<int>(2, 16));

        MipStreamingUploadBufferMb = BindAdvanced(config, SectionRendering,
            "MipStreaming RAM staging buffer (MB, 0 for auto)", 0,
            "Size in MB of the system RAM staging buffer Unity uses while loading textures off disk onto your GPU. Completely overrides the game's 16-64 MB MIP Streaming buffer size slider while active (and restores it if disabled; explicit values clamp to 16-256 MB because the game doubles this during raid loading up to Unity's 512 MB cap).\n"
            + "Auto (0) picks by usable system RAM: 32 MB (<16 GB PCs), 64 MB (16 GB PCs), or 128 MB (32+ GB PCs).\n"
            + "Impact: System RAM (tiny cost) and faster texture streaming bursts with fewer hiccups. Does NOT use GPU VRAM.\n"
            + "Safety: High. Default: 0 (auto). Recommended: Leave at 0.",
            58, new AcceptableValueRange<int>(0, 256));

        MipStreamingMaxIoRequests = BindAdvanced(config, SectionRendering,
            "MipStreaming max concurrent disk reads (0 for auto)", 0,
            "Maximum number of simultaneous texture file read requests queued to your drive. Completely overrides the game's 256-1024 MIP Streaming disk usage intensity slider while active (and restores it if disabled; explicit values clamp to 256-4096).\n"
            + "What to know: Higher does NOT read more total data or wear out your SSD; it just prevents Unity from artificially queuing and delaying texture sharpening on fast SSDs/NVMe. Auto (0) uses 1024 (Unity's standard default; vanilla game defaulted to 512). On mechanical HDDs or Steam Deck microSD cards, lowering to 256-512 reduces seek contention.\n"
            + "Impact: Texture pop-in speed on SSDs (zero steady-state CPU/VRAM cost).\n"
            + "Safety: High. Default: 0 (auto = 1024). Recommended: Leave at 0 (or 256-512 on HDD/microSD).",
            57, new AcceptableValueRange<int>(0, 4096));

        MipStreamingRetainUnusedMips = BindAdvanced(config, SectionRendering,
            "MipStreaming keep cached textures on camera turns", true,
            "Turns off Unity's streamingTextureDiscardUnusedMips debug flag so already-loaded textures stay cached in VRAM up to your budget instead of being evicted the moment you turn your head (Unity still evicts distant textures automatically whenever VRAM reaches budget).\n"
            + "What to know: Keeping this ON eliminates turn-around texture blur and streaming stutter. On tight 6-8 GB GPUs (or 8-12 GB GPUs running 4K/OBS/heavy ReShade), toggling OFF restores vanilla immediate eviction to keep steady VRAM usage lower.\n"
            + "Impact: Turn-around sharpness and stutter vs slightly higher steady VRAM usage.\n"
            + "Safety: High (live-switchable). Default: ON. Recommended: Keep ON (try OFF if VRAM-starved on 6-8 GB GPUs).",
            56);

        ProtectFirstPersonWeaponMips = BindAdvanced(config, SectionRendering,
            "Keep held weapon, attachments, and hands sharp", true,
            "Locks all streaming textures on your currently held weapon, scopes, attachments, gloves, and watch at full resolution (Mip 0 / full detail), and releases them cleanly when you swap weapons or leave raid.\n"
            + "Why it was patched: Game weapon and attachment files have inconsistent streaming flags, so even with generous VRAM budgets some attachments (like scopes and mounts) could randomly turn blurry in your hands.\n"
            + "Impact: Negligible VRAM (~30-80 MB for your active gun) for guaranteed razor-sharp first-person gear.\n"
            + "Safety: High (zero leaks; tracks active weapon automatically). Default: ON. Recommended: Keep ON.",
            55);

        FixGpuDrivenMipStreaming = BindAdvanced(config, SectionRendering,
            "Sharpen GPU-instanced grass, rocks, and windows", true,
            "Drives texture streaming resolution for GPU-instanced foliage, small rocks, and windows (which bypass Unity's standard renderer tracker and otherwise stay stuck 2 mip levels blurry even right next to you).\n"
            + "Impact: Tiny VRAM (~7-25 MB on typical maps) and zero measurable CPU cost (~0.5 Hz check); automatically steps down on low-VRAM GPUs so nearby world props stay prioritized.\n"
            + "Safety: High (respects Unity's VRAM budget and restores original state cleanly on raid exit or toggle OFF). Default: ON. Recommended: Keep ON.",
            54);

        MainCameraMipBiasOffset = BindAdvanced(config, SectionRendering,
            "World texture sharpness offset", 0.0f,
            "Optional fine-tuning offset for main-camera world texture streaming sharpness while MipStreaming is ON. 0.0 keeps accurate native and DLSS/FSR sharpness; negative values (-0.5) sharpen triplanar and detail surfaces at slightly higher VRAM cost; positive values (+0.5) save VRAM on 6-8 GB GPUs.\n"
            + "Impact: VRAM vs world texture sharpness.\n"
            + "Safety: High (live-switchable). Default: 0.0. Recommended: Leave at 0.0.",
            53, new AcceptableValueRange<float>(-1.0f, 1.0f));

        OpticCameraMipBiasOffset = BindAdvanced(config, SectionRendering,
            "Scope view texture sharpness offset", 0.0f,
            "Fine-tunes texture resolution inside magnified picture-in-picture scopes while MipStreaming is ON. 0 keeps native sharpness; positive values (+0.5 to +1.0) use slightly lower-res textures through scopes to save VRAM; negative values force sharper distant textures at higher VRAM cost.\n"
            + "Impact: VRAM during ADS (especially helpful on 6-8 GB GPUs on Streets).\n"
            + "What to know: Vanilla had no separate scope control and upscalers like DLSS/FSR could accidentally force overly heavy textures inside scopes. Compatible with DERP.\n"
            + "Safety: High (visual sharpness trade-off only if raised above 0). Default: 0.0. Recommended: 0.0 (or +0.5 on 6-8 GB GPUs).",
            52, new AcceptableValueRange<float>(-1.0f, 2.0f));

        SortOpaqueByMaterial = BindStandard(config, SectionRendering,
            "Optimize 3D object sorting for", OpaqueSortTarget.CPU,
            "Chooses whether the main raid camera sorts solid 3D world objects to save CPU work or GPU work.\n"
            + "CPU (default): Groups objects by material/shader to cut CPU render-state overhead on modern desktop GPUs.\n"
            + "GPU: Restores vanilla front-to-back depth sorting (early-Z rejection), which can improve FPS on weaker or fill-rate-bound GPUs (laptops, 6-8 GB cards, Steam Deck/ROG Ally APUs).\n"
            + "Impact: CPU vs GPU trade-off (live-switchable in raid).\n"
            + "Safety: Lossless (identical visuals). Default: CPU. Recommended: CPU on modern desktop GPUs; try GPU if GPU-bound.",
            51);

        DisableOtherMuzzleShadows = BindAdvanced(config, SectionRendering,
            "Disable shadows on other characters muzzle flashes", true,
            "Every time a bot or other player fires a gun, vanilla spawns a shadow-casting light on their muzzle that forces an extra shadow pass for that frame.\n"
            + "What it changes: Keeps the muzzle flash glow and light illumination intact, but disables real-time shadows cast by other characters' muzzle flashes (your own gun is untouched).\n"
            + "Impact: CPU + GPU (smooths out sudden micro-stutters during intense multi-bot firefights).\n"
            + "Safety: High (almost unnoticeable visual difference in combat). Default: ON. Recommended: Keep ON.",
            50);

        CacheCloudCommandBuffers = BindAdvanced(config, SectionRendering,
            "Cache sky cloud drawing commands", true,
            "Reuses the game's sky-cloud camera command lookup instead of searching for it repeatedly every frame, automatically refreshing if screen resolution or graphics quality changes.\n"
            + "Impact: CPU (small steady main CPU thread cleanup).\n"
            + "Safety: Lossless (safe with cloud/weather mods). Default: ON. Recommended: Keep ON.",
            40);

        FixDecalArraysAndIconRenders = BindAdvanced(config, SectionRendering,
            "Fix stuck decal textures and failed item icon renders", true,
            "Fixes two MipStreaming bugs: wall and floor decals (blood, bullet holes, grime) that were copied into their shared texture arrays while still low-res stay blurry or solid-colored for the whole raid, and an item icon whose render fails or times out stays a permanent loading icon until restart.\n"
            + "What it changes: Re-copies a decal array slice once its full-resolution texture is loaded, and clears the failed icon from the icon cache so the next request renders it again.\n"
            + "Impact: Visual correctness (sharp decals, no stuck item icons). Only active while MipStreaming is ON.\n"
            + "Safety: Lossless bug fixes. Default: ON. Recommended: Keep ON.",
            49);

        MipLimitFromTextureQuality = BindAdvanced(config, SectionRendering,
            "Apply texture quality as a mipmap limit while MipStreaming is on", true,
            "With MipStreaming ON, vanilla drops the game's texture quality limit to full resolution, so Medium and Low texture quality no longer shrink textures that cannot stream (~5 GB on Streets).\n"
            + "What it changes: Keeps the game's own texture quality limit (Medium drops one detail level, Low drops two) with MipStreaming ON, so textures that cannot stream are reduced exactly as with MipStreaming OFF. Streaming textures already follow texture quality and are unchanged.\n"
            + "Limits: the held weapon and upscaler sharpening (DLSS/FSR) cannot go below the quality limit, and item icons rendered under it are not saved to the game's icon cache.\n"
            + "Impact: VRAM (measured on Streets: Medium 15 GB -> 10.8 GB peak). No effect on High texture quality.\n"
            + "Safety: High (live-switchable). Default: ON. Recommended: Keep ON.",
            48);

        MarkItemTexturesStreamable = BindAdvanced(config, SectionRendering,
            "Mark item and weapon textures as streamable (restart required)", true,
            "Many item and weapon files ship their textures with streaming turned off, so every loaded item keeps full-resolution textures in VRAM even with MipStreaming ON.\n"
            + "What it changes: While the game loads an item or weapon file, EngineFixes flags its eligible textures as streamable in memory (files on disk are never modified). A small index is built in the background on first launch and after game updates (BepInEx/cache/ODT-EngineFixes); files not indexed yet load normally.\n"
            + "Impact: VRAM (measured on Streets with High textures: 14.5 GB -> 13.6 GB peak).\n"
            + "What to know: Requires a game restart after changing, and after turning MipStreaming ON in the game's Graphics settings.\n"
            + "Safety: High (any file that cannot be read safely loads exactly as vanilla). Default: ON. Recommended: Keep ON.",
            47);

        // =====================================================================
        // Section 4: Physics and Movement
        // =====================================================================

        EnablePhysicsAndMovement = BindStandard(config, SectionPhysics,
            "Enable physics and movement fixes", true,
            "Master switch for collision grid improvements, dead bot collider cleanup, vaulting scan fixes, distant shell physics culling, BTR and tripwire physics releases, the post-death bot floor-sink fix, and first-person sway smoothing (Limit raid physics simulation to 60 Hz below is an independent opt-in toggle).\n"
            + "Impact: CPU (noticeable savings in heavy bot raids and high-FPS movement).\n"
            + "Safety: High (strictly preserves gameplay feel; auto-disables individual sub-fixes if incompatible mods are detected).\n"
            + "Default: ON. Recommended: Keep ON.",
            100);

        CapRaidPhysics60Hz = BindStandard(config, SectionPhysics,
            "Limit raid physics simulation to 60 Hz", false,
            "Opt-in: Does NOT cap your FPS. Vanilla runs raid movement and physics steps on every single rendered frame (so at 150 FPS, physics steps 150 times per second instead of 60). Turning this ON limits raid physics to a steady 60 steps per second whenever FPS is above 60, and passes straight through below 60 FPS.\n"
            + "Impact: CPU (meaningful FPS boost if you play above 90-100+ FPS).\n"
            + "What to know: Left OFF by default because players on high-refresh monitors can sometimes perceive subtle differences in physics feel when stepping at 60 Hz vs frame rate.\n"
            + "Safety: Medium-High (live-switchable, no slow-motion or hitch exploits). Default: OFF. Recommended: Try ON if you play above 90 FPS and want extra CPU headroom.",
            90);

        FinerPhysicsBroadphase = BindAdvanced(config, SectionPhysics,
            "Use finer map collision grid", true,
            "Divides the map's physics collision search area into a finer 16x16 grid on raid load instead of vanilla's coarser layout.\n"
            + "Why it was patched: Smaller grid cells mean bullets, bots, and movement checks test far fewer unrelated nearby collision shapes.\n"
            + "Impact: CPU (faster physics queries in dense indoor areas and multi-bot raids).\n"
            + "Safety: Lossless (exact same collisions and hit registration). Default: ON. Recommended: Keep ON.",
            80);

        SkipUnusedHitTriggers = BindAdvanced(config, SectionPhysics,
            "Skip unused collision trigger checks", true,
            "Turns off Unity physics overlap checks between character hit-collider layers that vanilla never listens to.\n"
            + "What to know: Automatically detects if any installed mod (such as DoorDash or custom trigger-based mods) listens to physics triggers and safely disables itself to avoid breaking mod interactions.\n"
            + "Impact: CPU (fewer wasted physics overlap checks around bots and players).\n"
            + "Safety: Very high (self-disables when other mods need triggers). Default: ON. Recommended: Keep ON.",
            70);

        FixVaultingRaycasts = BindAdvanced(config, SectionPhysics,
            "Fix excessive vaulting obstacle scans", true,
            "Fixes four vanilla vaulting bugs: stops non-local players from running local auto-vault checks, stops your PMC from firing ~41 obstacle distance scans (raycasts) per frame into completely flat ground, stops scanning while airborne/prone/standing still, and fixes a stuck vault key after Alt-Tab.\n"
            + "What to know: Automatically yields and turns itself off if BetterClimbing is installed (since BetterClimbing manages vaulting directly).\n"
            + "Impact: CPU (cuts wasted physics obstacle scans every frame).\n"
            + "Safety: Very high (vaulting feels identical or cleaner). Default: ON. Recommended: Keep ON.",
            60);

        AutoVaultScanHz = BindAdvanced(config, SectionPhysics,
            "Auto-vault scan rate (checks per second)", 20,
            "Limits how many times per second automatic vaulting scans for climbable ledges in front of you when Fix excessive vaulting obstacle scans is active (vanilla scans every single frame, 60-200+ times/sec).\n"
            + "Impact: CPU (20 checks/sec = once every 50 ms, which is still faster than human reaction time while cutting obstacle scan work by 3-8x).\n"
            + "Safety: High. Default: 20 Hz. Recommended: Leave at 20 Hz (raise to 30-40 if you use auto-vault heavily and want instant ledge detection).",
            55, new AcceptableValueRange<int>(10, 120));

        OptimizeCombatPhysics = BindAdvanced(config, SectionPhysics,
            "Fix dead bot colliders, laser spam, and BTR physics", true,
            "Fixes four combat physics waste bugs: ignores disabled bot collision shapes parked at world origin (0,0,0), limits distant ejected shell casing bounce physics, caches laser beam lookups and throttles distant non-local lasers, and reduces out-of-view BTR ground-height checks.\n"
            + "Impact: CPU (especially noticeable on Streets with BTR active and in big scav/PMC shootouts).\n"
            + "Safety: High (zero impact on ballistics, hitboxes, or your own lasers/shells). Default: ON. Recommended: Keep ON.",
            50);

        ShellPhysicsMaxDistance = BindAdvanced(config, SectionPhysics,
            "Spent shell casing bounce distance (meters, 0 for default)", 25f,
            "Maximum distance from you (in meters) at which ejected brass shell casings simulate full physics bounces off the ground. Vanilla simulates bouncing shells even 180 meters away. Set to 0 for exact vanilla behavior.\n"
            + "Impact: CPU (reduces physics spikes during distant bot gunfights).\n"
            + "What to know: Shells within 25 m (including all of your own and nearby enemies) still bounce and clink normally; distant ones simply skip ground-bounce physics.\n"
            + "Safety: High. Default: 25 m. Recommended: Leave at 25 m.",
            45, new AcceptableValueRange<float>(0f, 200f));

        ReleaseParkedBtrPhysics = BindAdvanced(config, SectionPhysics,
            "Release the parked BTR from physics", true,
            "Vanilla registers the BTR's suspension body with the game's physics step every time the BTR starts driving and never unregisters it when the BTR stops, so a parked BTR keeps Physics.Simulate running every frame for the rest of the raid.\n"
            + "What it changes: Unregisters the suspension body each time the BTR stops (the game re-registers it on the next departure).\n"
            + "Impact: CPU (the physics step can switch off again while the BTR is parked; Woods only, Streets never enables the suspension).\n"
            + "What to know: Runs on every machine including FIKA clients, since each machine simulates its own BTR suspension.\n"
            + "Safety: Lossless (the parked BTR body is not simulated anyway). Default: ON. Recommended: Keep ON.",
            40);

        SkipBtrSuspension = BindAdvanced(config, SectionPhysics,
            "Skip BTR suspension bobbing (Streets behaviour on every map)", true,
            "Vanilla switches on a sprung suspension body while the BTR drives on Woods, which keeps Physics.Simulate running every frame for the whole drive. Streets never switches it on.\n"
            + "What it changes: Never switches the BTR suspension on, so every map behaves like Streets.\n"
            + "Impact: CPU (measured in a Woods raid: physics step active on 9% of frames instead of 35%, Physics.Simulate ~1.1 -> ~0.25 ms per frame).\n"
            + "What to know: The BTR body no longer bobs or settles over bumps. Driving, passengers, turret and hits are unchanged. Applies from the BTR's next departure. Runs on every machine including FIKA clients.\n"
            + "Safety: Medium (visual only). Default: ON. Recommended: Keep ON.",
            35);

        ReleaseIdleTripwires = BindAdvanced(config, SectionPhysics,
            "Stop planted tripwires from running physics", true,
            "Vanilla registers every planted tripwire (the Partisan boss plants up to ~30) with the game's physics step for the rest of the raid, only so its trigger can notice walk-ins, which keeps Physics.Simulate running on most frames.\n"
            + "What it changes: Unregisters armed wires and checks player and bot walk-ins itself every frame, then calls the game's own tripwire trigger handling (bot ignore chance and FIKA authority stay vanilla).\n"
            + "Impact: CPU (the physics step can switch off again on maps with planted wires).\n"
            + "What to know: Doors and other animated non-player objects no longer set off a wire unless something else is running the physics step at that moment. Loot, grenades and ragdolls still trigger wires as in vanilla.\n"
            + "Safety: High. Default: ON. Recommended: Keep ON.",
            30);

        KeepTransformSyncAfterDeath = BindAdvanced(config, SectionPhysics,
            "Fix bots falling through the map after your corpse is looted", true,
            "Vanilla bug: when you die holding an item and someone loots that item from your corpse, the game stops syncing object positions to the physics engine for the rest of the raid, and bots sink into the ground and fall through the map.\n"
            + "What it changes: Keeps the game's own per-frame transform sync running after that point, exactly as it ran while you were alive.\n"
            + "Impact: Bugfix (same per-frame cost as while you were alive).\n"
            + "Safety: Lossless. Default: ON. Recommended: Keep ON.",
            25);

        SmoothViewmodelSway = BindAdvanced(config, SectionPhysics,
            "Smooth first-person weapon sway between 50 Hz ticks", true,
            "Vanilla computes first-person weapon sway, recoil, breathing, bob and wall pullback at a fixed 50 Hz, so above 50 FPS your weapon, hands and camera move in visible steps.\n"
            + "What it changes: Blends those effects between the 50 Hz ticks for your own first-person view (normal, mounted and stationary weapons, in raids and the Hideout Shooting Range). The simulation itself is unchanged.\n"
            + "Impact: Visual smoothness (no measurable CPU cost).\n"
            + "What to know: Adds up to ~20 ms of latency to those effects; shots follow the weapon pose on screen. Disabled on FIKA Headless.\n"
            + "Safety: High. Default: ON. Recommended: Keep ON.",
            20);

        // =====================================================================
        // Section 5: Memory and Stutter Reduction
        // =====================================================================

        EnableMemoryAndAllocOpt = BindStandard(config, SectionMemory,
            "Enable memory and stutter reductions", true,
            "Master switch for eliminating unnecessary per-frame throwaway memory, prewarming compiled scripts in the menu, and coordinating memory cleanup (garbage collection) to reduce mid-raid micro-stutters.\n"
            + "Impact: CPU + frame pacing (fewer first-time script compile stalls and garbage-collection hitches during raids and menus).\n"
            + "Safety: High (all default-ON sub-fixes are lossless; aggressive Raid GC Pause is opt-in).\n"
            + "Default: ON. Recommended: Keep ON.",
            100);

        PauseRaidGc = BindStandard(config, SectionMemory,
            "Pause memory GC cleanups in raids (stops stutters, high-RAM PCs, >32GB, 64GB if modded)", false,
            "Opt-in: Normally the engine pauses the game briefly every so often to clean up temporary script memory (garbage collection / GC), which can cause sharp mid-firefight stutters. Turning this ON keeps automatic GC paused during raids and instead relies on a RAM-growth safety limit plus optional incremental cleanups while in inventory.\n"
            + "Impact: Eliminates mid-fight GC stutters at the cost of higher RAM usage during raids (always cleans up on raid exit).\n"
            + "What to know: Requires at least the game's 25 GB usable RAM threshold (blocks 16 GB PCs and 24 GB UMA handhelds with a 4 GB GPU carveout, logging a clear warning if enabled). Keep OFF on heavily modded 32 GB installs where RAM already nears 32 GB (which can push Windows into pagefile swaps) or alongside other GC/RAM-cleaner mods.\n"
            + "Safety: High on 64 GB RAM (or light 32 GB installs with a 2-3 GB safety limit). Default: OFF. Recommended: ON for 64 GB RAM, OFF for 16 GB or heavily modded 32 GB RAM.",
            90);

        PrewarmJitMethods = BindStandard(config, SectionMemory,
            "Prewarm compiled game scripts in menu", true,
            "The scripting runtime normally compiles each game and mod function the very first time it runs, which causes sharp micro-stutters the first time a weapon fires, a bot spawns, or an effect plays in a session.\n"
            + "What it changes: Remembers which scripts compiled in earlier sessions and pre-compiles them in small slices while you sit in the menu (pausing during raids and inside the 3D Hideout), prioritizing scripts that previously ran on the main thread during raids.\n"
            + "Impact: Frame pacing (eliminates first-encounter script compilation hitches in raids; zero steady-state raid CPU cost).\n"
            + "Safety: High (skips patched methods and lazy static initializers, quarantines any failing entry, and auto-imports an existing FuckThisJIT cache on first run). Default: ON. Recommended: Keep ON.",
            85);

        RecordJitMethods = BindAdvanced(config, SectionMemory,
            "Record newly compiled scripts for future launches", true,
            "Records which scripts the runtime compiles during menus, Hideout, and raids and saves their build-independent list to BepInEx/cache/ODT-EngineFixes/JitPrewarmMethods.tsv (saved off the main thread so menus never hitch).\n"
            + "What to know: Turning this OFF detaches the native compile listener completely (zero overhead) while still prewarming everything already in your cache.\n"
            + "Impact: Negligible (only runs when a script compiles for the very first time in a session).\n"
            + "Safety: High (live-switchable). Default: ON. Recommended: Keep ON.",
            84);

        JitPrewarmBudgetMs = BindAdvanced(config, SectionMemory,
            "Script prewarm menu frame budget (ms)", 4.0f,
            "Maximum milliseconds per menu frame that script recording and prewarming may share. Lower values keep menu FPS higher; higher values finish the one-time warmup pass sooner.\n"
            + "What to know: Only runs while in the menu (never in raids or while walking around the 3D Hideout). On FIKA Headless (1 FPS idle menu), EngineFixes automatically uses a larger slice so warmup finishes before players connect.\n"
            + "Impact: Menu smoothness vs warmup speed (zero raid impact).\n"
            + "Safety: High (live-switchable). Default: 4.0 ms. Recommended: 4.0 ms (lower to 2.0 ms if you want ultra-high menu FPS).",
            83, new AcceptableValueRange<float>(0.5f, 16.0f));

        RaidGcHeadroomGb = BindAdvanced(config, SectionMemory,
            "Force raid memory cleanup after RAM growth (GB)", 4,
            "Safety valve for Pause memory GC cleanups in raids: if script memory grows by this many GB during a raid, EngineFixes forces a cleanup automatically so your PC never runs out of RAM.\n"
            + "Impact: RAM headroom vs frequency of mid-raid safety cleanups.\n"
            + "What to know: Lower (2-3 GB) is safer on 32 GB PCs; 4-8 GB lets most raids finish with zero forced cleanups on 64 GB PCs. Avoid raising above 8 GB without inventory cleanup enabled, or a single forced cleanup on a huge heap can cause a multi-second mid-fight freeze.\n"
            + "Safety: High. Default: 4 GB. Recommended: 2-3 GB on 32 GB RAM, 4-8 GB on 64 GB RAM.",
            80, new AcceptableValueRange<int>(1, 32));

        CoordinateInventoryGc = BindAdvanced(config, SectionMemory,
            "Run small memory cleanups when opening inventory", true,
            "Only used when Pause memory GC cleanups in raids is ON. When you open your inventory after enough RAM has grown, instead of letting SPT trigger a long full-pause cleanup, this starts a capped 20 ms incremental cleanup slice and finishes any remaining work in tiny 8 ms slices while you stay in your inventory (pausing immediately when you close it).\n"
            + "Impact: Completes memory cleanups even on large modded heaps while looting so RAM stays below the safety valve without mid-fight stutters or long inventory freezes.\n"
            + "Safety: High. Default: ON. Recommended: Keep ON whenever Raid GC Pause is enabled.",
            75);

        InventoryGcMinGrowthMb = BindAdvanced(config, SectionMemory,
            "Inventory cleanup minimum RAM growth (MB)", 512,
            "Minimum script memory growth (in MB) required before opening your inventory triggers a 20 ms cleanup slice. Only used when Raid GC Pause and Inventory cleanup are ON.\n"
            + "Impact: Prevents pointless cleanups when you rapidly open and close your inventory.\n"
            + "Safety: High. Default: 512 MB. Recommended: Leave at 512 MB.",
            70, new AcceptableValueRange<int>(128, 4096));

        InventoryGcCooldownSec = BindAdvanced(config, SectionMemory,
            "Inventory cleanup cooldown (seconds)", 45,
            "Minimum time in seconds between inventory cleanup slices. Only used when Raid GC Pause and Inventory cleanup are ON.\n"
            + "Impact: Prevents back-to-back inventory opens from repeating cleanup slices.\n"
            + "Safety: High. Default: 45 seconds. Recommended: Leave at 45 seconds.",
            65, new AcceptableValueRange<int>(5, 300));

        ReuseTlsBuffers = BindAdvanced(config, SectionMemory,
            "Reuse encrypted network connection buffers", true,
            "Every time the client talks to the local SPT server over HTTPS, the networking layer allocates and throws away fresh 16 KB temporary buffers.\n"
            + "What it changes: Reuses existing buffers in place when they are already the right size.\n"
            + "Impact: RAM/stutters (cuts background garbage creation in menus, flea, and traders).\n"
            + "Safety: Lossless (zero behavior change). Default: ON. Recommended: Keep ON.",
            60);

        ReuseEmptyGuiLayout = BindAdvanced(config, SectionMemory,
            "Reuse empty mod overlay layout memory", true,
            "Many BepInEx mods draw debug or HUD overlays using Unity's older overlay system (OnGUI), which creates throwaway layout memory every frame even when no overlay is open.\n"
            + "What it changes: Resets and reuses untouched empty layout groups in place.\n"
            + "Impact: CPU + stutters (reduces continuous per-frame memory churn from installed mods).\n"
            + "Safety: Lossless (does not affect F12 or any mod windows). Default: ON. Recommended: Keep ON.",
            55);

        CoalesceAsyncLogTimers = BindAdvanced(config, SectionMemory,
            "Coalesce async log flush timers", true,
            "When the game or a mod writes frequent log messages, the logging library re-arms a shared .NET timer on every single message, creating a global lock storm between game threads and the background timer thread.\n"
            + "What it changes: Coalesces repeated timer re-arms per log target while keeping normal on-demand idle behavior (zero idle polling).\n"
            + "Impact: CPU (eliminates multi-millisecond log lock stalls from chatty mods or game systems).\n"
            + "Safety: Lossless (all log messages still flush cleanly to disk within milliseconds). Default: ON. Recommended: Keep ON.",
            52);

        TrimVanillaFrameAllocs = BindAdvanced(config, SectionMemory,
            "Remove redundant per-frame memory allocations", true,
            "Eliminates several tiny memory allocations vanilla makes on every single frame (such as creating temporary objects just to check if your gun has an underbarrel grenade launcher, checking empty strings, and refreshing Hideout/world ticks).\n"
            + "Impact: CPU + stutters (reduces steady garbage buildup during raids so GC triggers less often).\n"
            + "Safety: Lossless (identical gameplay). Default: ON. Recommended: Keep ON.",
            50);

        FixAssetPoolLeaks = BindAdvanced(config, SectionMemory,
            "Fix leaked asset bundles and incomplete object pools", true,
            "Fixes vanilla asset-pool leaks and pooling bugs: releases duplicate bundle references overwritten when two background loads hit the same item at once, cleans up canceled or failed object pools that raid exit otherwise skips forever, disposes the zombie player pool alongside the normal player pool, strips leftover corpse joints and rigidbodies before weapon/meds prefabs return to active pools, and guards pool teardown against missing parent objects and double-dispose errors.\n"
            + "Impact: RAM + VRAM + physics stability (prevents bundle leaks across multi-raid sessions and prevents pooled spring-joint corpse glitches).\n"
            + "Safety: Lossless bug fixes (active on both client and FIKA Headless). Default: ON. Recommended: Keep ON.",
            45);

        FlushItemPoolsOnRaidExit = BindAdvanced(config, SectionMemory,
            "Unload cached item and ammo pools after raids", true,
            "By default, the game keeps cached item and ammo object pools (and their textures and bundles) loaded across two additional raids, which lets multi-raid sessions pile up several extra GB of old loot textures from previous maps like Streets when entering Lighthouse.\n"
            + "What it changes: Unloads those cached item and ammo pools cleanly when a raid finishes so your next raid starts with a clean RAM and VRAM footprint (weapons, attachments, and magazines already unload after every raid in vanilla).\n"
            + "Impact: Massive multi-raid RAM and VRAM savings (and avoids multi-raid MipStreaming slowdown) at the cost of roughly 0.5-1.5 seconds extra loading on the next raid on an SSD.\n"
            + "Safety: High (live-switchable; active on both client and FIKA Headless). Default: ON. Recommended: Keep ON (turn OFF only if running from a slow mechanical HDD and replaying the same map back-to-back).",
            40);

        // =====================================================================
        // Section 6: Menu and UI Performance
        // =====================================================================

        EnableMenuAndUiOpt = BindStandard(config, SectionMenuUi,
            "Enable menu, stash, and trader speedups", true,
            "Master switch for fixing menu, stash, trader, flea market, and inventory freezes and stutters. In testing, these cut max menu hitches by over 50% and dropped menu garbage allocations by ~50-80%.\n"
            + "Impact: Menu/UI CPU and stutters (much faster trader screens, stash scrolling, flea browsing, and item moving).\n"
            + "Safety: Very high (fully compatible with UI and inventory mods like Foldables and UIFixes).\n"
            + "Default: ON. Recommended: Keep ON.",
            100);

        FastMongoIdParse = BindAdvanced(config, SectionMenuUi,
            "Speed up item ID parsing and trader category checks", true,
            "Every item in the game has a 24-character hex ID. Vanilla reads these using slow text-splitting code that creates throwaway memory thousands of times when opening traders or filtering items, and checks trader categories one by one.\n"
            + "What it changes: Uses a fast direct ID reader with zero temporary memory and an instant lookup table for trader categories.\n"
            + "Impact: Menu/UI CPU (snappier trader, flea, and stash loading).\n"
            + "Safety: Lossless (exact same item IDs and categories). Default: ON. Recommended: Keep ON.",
            90);

        FastItemDeserializer = BindAdvanced(config, SectionMenuUi,
            "Speed up loading item data from server", true,
            "When loading item databases, quests, traders, stash, or flea market results from the SPT server, vanilla parses every response twice through a giant temporary JSON tree, re-scans 54 data converters for every field, and re-inspects item layouts from scratch.\n"
            + "What it changes: Reads backend response envelopes in a single pass, caches JSON converter lookups per converter list, caches item property maps, and reuses data readers per thread.\n"
            + "Impact: Startup + Menu/UI CPU (shorter cold boot, faster stash load, flea searches, and trader refreshes, with much less memory churn).\n"
            + "Safety: Lossless (produces identical objects and tracks converter list changes automatically). Default: ON. Recommended: Keep ON.",
            85);

        FastWishlistEvents = BindAdvanced(config, SectionMenuUi,
            "Fix wishlist slowdown when browsing many items", true,
            "Every visible item icon listens for wishlist updates. Vanilla stores those listeners in a giant chain that has to be copied from scratch whenever an icon appears or scrolls off screen, turning large stashes and traders into a snowballing freeze that gets worse the more items you have.\n"
            + "What it changes: Replaces that slow chain with a fast direct list.\n"
            + "Impact: Menu/UI CPU (major reduction in trader/stash scroll freezes).\n"
            + "Safety: Lossless (wishlist stars and notifications work identically). Default: ON. Recommended: Keep ON.",
            80);

        FastHandbookLookup = BindAdvanced(config, SectionMenuUi,
            "Speed up item category and handbook lookups", true,
            "Filtering and sorting items constantly checks whether an item belongs to a parent category in the Handbook, creating throwaway memory on every check.\n"
            + "What it changes: Walks parent categories with zero throwaway memory and remembers non-matching checks so it does not repeat them.\n"
            + "Impact: Menu/UI CPU (faster stash sorting, flea filters, and trader tabs).\n"
            + "Safety: Lossless (identical category matching). Default: ON. Recommended: Keep ON.",
            75);

        FastFilterPanel = BindAdvanced(config, SectionMenuUi,
            "Speed up stash, flea, and trader filter tabs", true,
            "Filter category tabs repeatedly run slow type checks, create throwaway lists while building tabs, and redundantly refresh button states even when nothing changed.\n"
            + "What it changes: Caches type checks, indexes handbook filter tabs for instant lookup, and skips redundant button refreshes.\n"
            + "Impact: Menu/UI CPU (faster switching between trader and stash filter tabs).\n"
            + "Safety: Lossless (all filter tabs behave identically). Default: ON. Recommended: Keep ON.",
            70);

        TrimTradingItemViewRebuilds = BindAdvanced(config, SectionMenuUi,
            "Skip redundant trader and wishlist icon redraws", true,
            "Trader and wishlist item grids repeatedly re-apply unchanged text, icon sizes, transparency, and visibility flags on every refresh, forcing Unity to rebuild UI layouts over and over.\n"
            + "What it changes: Checks if a visual property actually changed before writing it, and combines multi-pass visibility checks into one pass.\n"
            + "Impact: Menu/UI CPU (smoother trader and wishlist scrolling).\n"
            + "Safety: Lossless (prices, icons, and badges look identical). Default: ON. Recommended: Keep ON.",
            65);

        FastCompoundExtraSize = BindAdvanced(config, SectionMenuUi,
            "Speed up bag and rig size calculations", true,
            "Calculating the grid size of weapons with attachments or foldable stocks creates throwaway memory every time you hover or drag an item.\n"
            + "What it changes: Reuses a single scratch list and checks attachment slots directly with zero throwaway memory.\n"
            + "Impact: Menu/UI CPU (smoother dragging and hovering over modded guns and rigs).\n"
            + "Safety: Lossless (fully compatible with Foldables and custom attachment mods). Default: ON. Recommended: Keep ON.",
            60);

        FastUiBindableEvents = BindAdvanced(config, SectionMenuUi,
            "Speed up UI event listeners in menus", true,
            "Five heavily used UI notifications (item examine, item selection, item closing, screen resize, and general menu updates) suffer the same slow list-copying problem as the wishlist whenever hundreds of item tiles are created or closed.\n"
            + "What it changes: Upgrades those five notifications to fast direct lists with zero extra memory when only one thing is listening.\n"
            + "Impact: Menu/UI CPU (cuts hitches when opening large containers, traders, and post-raid screens).\n"
            + "Safety: Lossless (all UI updates fire in exact order). Default: ON. Recommended: Keep ON.",
            55);

        // =====================================================================
        // Section 7: Troubleshooting and Benchmarks
        // =====================================================================

        DisableAllFixes = BindStandard(config, SectionDiagnostics,
            "Disable all fixes (A/B test)", false,
            "Temporarily switches off every EngineFixes optimization live (except pausing hidden menu videos) and restores vanilla engine code and settings so you can compare FPS or test whether EngineFixes is causing an issue.\n"
            + "Important: Always resets back to OFF automatically on game restart so you cannot accidentally leave the mod disabled.\n"
            + "Impact: Instant live ON vs OFF comparison.\n"
            + "Safety: High. Default: OFF. Recommended: Leave OFF during normal play.",
            100);

        DetailedPatchLogging = BindAdvanced(config, SectionDiagnostics,
            "Write detailed startup diagnostics to log", false,
            "Writes extra technical details (native patch addresses, build verification hashes, and MipStreaming budget details) into BepInEx/LogOutput.log for bug reports.\n"
            + "Impact: None on FPS (only logs during startup and major transitions).\n"
            + "Safety: Lossless. Default: OFF. Recommended: Leave OFF unless requested for a bug report.",
            90);

        // =====================================================================
        // Section 8: Raid Loading and Bot Spawns
        // =====================================================================

        EnableLoadingAndSpawnOpt = BindStandard(config, SectionLoading,
            "Enable raid loading and bot spawn speedups", true,
            "Master switch for removing avoidable waiting and repeated work while a raid loads, and for bot spawn stutter fixes during the raid.\n"
            + "Impact: Loading time + CPU (shorter raid loading and fewer frame spikes while bots spawn).\n"
            + "Safety: High (every change restores vanilla behavior when switched off, including in the middle of a load).\n"
            + "Default: ON. Recommended: Keep ON.",
            100);

        RaidJobSchedulerBudgetMs = BindStandard(config, SectionLoading,
            "Raid job scheduler budget (ms per frame, 0 for vanilla)", 1.0f,
            "While a bot spawns, the game's internal job scheduler re-runs its queue several times per frame for up to half a frame (4 ms at 120 FPS), mostly re-checking whether the bot's files have finished loading.\n"
            + "What it changes: Stops those repeat passes during the raid (not while loading) once this many milliseconds of the frame have passed. The first pass and the game's own frame-time rules are unchanged; work left over waits for the next frames first pass. Values between 0 and 0.25 use 0.25.\n"
            + "Impact: CPU (shorter scheduler spin while bots spawn; not measured yet).\n"
            + "Safety: High (live-switchable; not used on Fika Headless). Default: 1.0 ms. Recommended: 1.0 ms (0 restores vanilla).",
            95, new AcceptableValueRange<float>(0f, 4f));

        LoadingPriority = BindAdvanced(config, SectionLoading,
            "Background loading priority during raid load", LoadingPriorityMode.HighMapAndLoot,
            "Temporarily raises Unity's background loading priority during initial game startup and while the map loads (and optionally while loot files load), then restores the previous priority.\n"
            + "Impact: Loading time (more of each loading frame goes to integrating loaded assets).\n"
            + "Safety: High (the previous priority is restored when loading ends, fails, or is cancelled). Default: High (map and loot). Recommended: High (map and loot).",
            90);

        LoadingFrameLimit = BindAdvanced(config, SectionLoading,
            "Raid loading frame limit (FPS, 0 for vanilla)", 240,
            "Turns VSync off and sets this frame limit during initial game startup and while the map loads, then restores your own frame limit and VSync. Values between 1 and 59 use 60.\n"
            + "Impact: Loading time (the game's loading work runs once per frame, so a low frame cap slows loading).\n"
            + "Safety: High (your settings are restored when loading ends; settings you change during loading are kept; startup frame cap is skipped on Fika Headless). Default: 240. Recommended: 240 (0 restores vanilla).",
            85, new AcceptableValueRange<int>(0, 360));

        ExtraSceneLoadsInFlight = BindAdvanced(config, SectionLoading,
            "Extra map scenes loading at once (0 for vanilla)", 2,
            "Vanilla loads the scenes of each map part strictly one after another. This lets up to this many additional scenes load at the same time and activates each one as soon as it is ready, keeping the original order for the first scene.\n"
            + "Impact: Loading time.\n"
            + "Safety: High. Default: 2. Recommended: 2 (0 restores vanilla).",
            80, new AcceptableValueRange<int>(0, 4));

        ParallelSceneLoading = BindAdvanced(config, SectionLoading,
            "Use unbounded parallel scene loading (experimental)", false,
            "Experimental: Switches on the game's own unused parallel scene loader, which starts all scenes of a map part at once. Only used when Extra map scenes loading at once is 0.\n"
            + "Impact: Loading time (unmeasured).\n"
            + "What to know: Changes the order in which scenes activate; meant for testing only.\n"
            + "Safety: Medium. Default: OFF. Recommended: Keep OFF.",
            75);

        SkipRedundantLoadingWork = BindAdvanced(config, SectionLoading,
            "Skip redundant raid loading work", true,
            "Removes wasted work during startup, bundle loading, and raid loading: requests for built-in scene files that do not exist on disk, repeated whole-map bot zone searches while spawn points are created, per-asset frame yields while scanning loaded bundle names, 105 forced frame yields during startup shader registration, and logging-only full memory cleanups inside memory diagnostics.\n"
            + "Impact: Startup + loading time + CPU.\n"
            + "Safety: Lossless (identical scenes, bundles, shaders, spawn points, and real memory cleanups). Default: ON. Recommended: Keep ON.",
            70);

        ReuseUnchangedItemDatabase = BindAdvanced(config, SectionLoading,
            "Keep item database after raids when unchanged", true,
            "After every raid the game downloads the complete item database from the SPT server again and rebuilds it, even though it almost never changes while the game is running (several seconds each time, more with large item mods).\n"
            + "What it changes: Compares a fingerprint of the server item list with the one already loaded and keeps the loaded item database when they match.\n"
            + "Impact: Loading time (shorter return to the menu after a raid).\n"
            + "What to know: Any change to the list, or a failed or slow check, loads it the normal way. Left to SPT Speedups when that mod is installed.\n"
            + "Safety: High. Default: ON. Recommended: Keep ON.",
            68);

        SinglePassMemoryCleanup = BindAdvanced(config, SectionLoading,
            "Skip repeated second pass in memory cleanups", true,
            "Each time the game cleans up memory on a loading screen (while a raid loads and several times on the way back to the menu), it runs a full cleanup and then immediately a second full one. On a large modded heap every full cleanup freezes the game for a second or more.\n"
            + "What it changes: Runs the first full cleanup only.\n"
            + "Impact: Loading time (shorter raid loading and return to the menu).\n"
            + "What to know: Memory that only becomes free once finalizers have run is released by the next cleanup instead.\n"
            + "Safety: High. Default: ON. Recommended: Keep ON.",
            67);

        RemoveBotSpawnWaits = BindAdvanced(config, SectionLoading,
            "Remove bot spawn waits and disk checks", true,
            "Removes two bot spawn delays: the fixed 500 ms wait between each initial batch of bot profiles while the raid starts (now 1 ms; requests stay in order), and a disk check for a developer-only DebugBotData.txt file on every bot hostility check (1-3 ms per spawn).\n"
            + "Impact: Loading time + CPU (shorter raid start, fewer bot spawn spikes).\n"
            + "What to know: The missing debug file is remembered until the game restarts or this setting is switched off.\n"
            + "Safety: Lossless. Default: ON. Recommended: Keep ON.",
            65);

        AudioLoadingBatchSize = BindAdvanced(config, SectionLoading,
            "Audio loading batch size (300 for vanilla)", 1200,
            "Number of baked audio records the game reads per frame while the map loads. Vanilla reads 300 and then waits for the next frame.\n"
            + "Impact: Loading time.\n"
            + "Safety: Lossless (identical audio data and order; only used while the map loads). Default: 1200. Recommended: 1200 (300 restores vanilla).",
            60, new AcceptableValueRange<int>(300, 4800));

        SoundClipLoading = BindAdvanced(config, SectionLoading,
            "Sound clip loading", SoundClipLoadingMode.BackgroundAndWeaponPreload,
            "Vanilla loads many sound clips the first time they play, which stalls the frame (for example the first shot of each weapon).\n"
            + "Background: Loads those clips on Unity's background loading thread instead.\n"
            + "Background and weapon preload (default): Also starts loading a weapon's sounds when the weapon is first set up, before the first shot.\n"
            + "Impact: CPU + stutters (fewer first-play hitches). Weapon preload uses some extra RAM for loaded weapon sounds.\n"
            + "Safety: High (not used on Fika Headless). Default: Background and weapon preload. Recommended: Background and weapon preload.",
            55);

        // =====================================================================
        // Section 9: Experimental (Bot Perf Pass)
        // Temporary staging section for the 4-wave bot/core optimization pass.
        // Permanent destination section for each setting is noted in comments below.
        // =====================================================================

        // Permanent home: dissolve master switch after testing and promote individual settings.
        EnableBotPerfExperimental = BindStandard(config, SectionExperimental,
            "Enable experimental bot and core fixes", true,
            "Master switch for the experimental 5-wave bot performance, combat, and core-engine optimization pass (physics leak guards, zero-allocation cover graph search, per-bot loop/allocation fixes, bit-exact native animation/physics/scripting/Mono kernels, and dead-bot/audio/culling combat loop trims).\n"
            + "Impact: CPU + RAM + stability in bot-heavy raids (no bot animation throttling, no IK suppression, and zero AI behavior changes).\n"
            + "Safety: High (all sub-fixes are live-toggleable and obey Disable all fixes). Default: ON.",
            100);

        // Wave 1A - Permanent home: Section 3 (Graphics, Textures, and Raid Fixes -> alongside/inside FixAmbientAndSpawnLeaks)
        FixBrokenIndoorTriggers = BindAdvanced(config, SectionExperimental,
            "Guard against destroyed indoor trigger crashes", true,
            "Checks that indoor/outdoor trigger volumes are still alive before querying their transforms so map-rework mods that destroy donor triggers cannot cause NullReferenceExceptions that kill the indoor-check loop or break bot hit reactions and grenade cleanup.\n"
            + "Impact: Stability (prevents raid-long physics locks triggered by failed grenade explosions on map reworks).\n"
            + "Safety: Lossless bug fix (active on Solo, FIKA, and Headless). Default: ON.",
            95);

        // Wave 1A opt-in - Permanent home: Section 3 (Graphics, Textures, and Raid Fixes, opt-in)
        RecoverReplacementIndoorTriggers = BindAdvanced(config, SectionExperimental,
            "Recover replacement indoor triggers on map reworks (opt-in)", false,
            "Opt-in: When Guard against destroyed indoor trigger crashes is ON and a map-rework mod destroyed the base map's triggers while loading a replacement EnvironmentManager or TriggerGroup, hands control over to the live replacement triggers so indoor/outdoor audio and lighting keep working instead of falling back to all-outdoor.\n"
            + "Impact: Correct indoor/outdoor detection on map reworks like Lighthouse Rework.\n"
            + "Safety: Medium-High (inactive on vanilla maps where donor triggers stay alive; active on Solo, FIKA, and Headless). Default: OFF.",
            94);

        // Wave 1B+1C - Permanent home: Section 4 (Physics and Movement, alongside BTR & tripwire releases)
        FixPhysicsEntityLeaks = BindAdvanced(config, SectionExperimental,
            "Fix grenade, airdrop, prop, and corpse physics leaks", true,
            "Fixes five physics-simulation leaks: guarantees exploded grenades still delete themselves if blast damage throws an error, unregisters airdrops as soon as they touch down (and sweeps already-landed crates), unregisters infinite-lifetime clutter props once they sleep, cleans up PKM ammo belts that fall into the void, clears corpse interpolation once a ragdoll finishes settling, and releases settled DoorDash dislodged-door bodies once they sleep.\n"
            + "Impact: CPU (prevents Physics.Simulate from locking ON at 2-3 ms/frame for the rest of the raid).\n"
            + "Safety: Lossless (falling airdrops, active grenades, moving props, flying breached doors, and active ragdoll timers are untouched; active on Solo, FIKA, and Headless). Default: ON.",
            90);

        // Wave 1D - Permanent home: Section 4 (fold into SkipUnusedHitTriggers once verified)
        AllowAuditedTriggerMods = BindAdvanced(config, SectionExperimental,
            "Allow audited trigger mods (DoorDash, MapVariants, Icebreaker)", true,
            "Allows Skip unused collision trigger checks to stay active alongside three audited mods whose trigger callbacks never depend on character hitbox bones (DoorDash PlayerDamager verified via bytecode check, MapVariants TransitPoint hook, and Icebreaker's unused VolumetricFogAndMist FogVolume).\n"
            + "Impact: CPU (~0.65-0.75 ms/frame saved whenever physics simulation runs during ragdolls or grenades).\n"
            + "Safety: Very high (unknown trigger mods still automatically disable Skip unused collision trigger checks; live-switchable). Default: ON.",
            88);

        // Wave 2A - Permanent home: Section 8 (Raid Loading and Bot Spawns) or Section 4
        OptimizeBotCoverSearch = BindAdvanced(config, SectionExperimental,
            "Speed up bot cover-point graph search", true,
            "Replaces the base game's slow O(N^2) cover-search priority list, duplicate visited hash sets, 500-deep recursion, per-node heap allocations, and redundant hide-check closures with a flat value-type binary heap and generation-stamped visited array.\n"
            + "Impact: CPU + memory (~0.3-0.4 ms/frame average, ~1+ ms smoother combat spikes, and eliminates the #1 vanilla garbage allocator; full win on FIKA Headless too).\n"
            + "Safety: Lossless (bit-exact cover selection and tie-breaking; verified against vanilla). Default: ON.",
            80);

        // Wave 2B - Permanent home: Section 3 (FixAmbientAndSpawnLeaks) or Section 5 (Memory and Stutter Reduction)
        FixAiControllerDeadBotLeak = BindAdvanced(config, SectionExperimental,
            "Fix AI controller dead-bot memory leak", true,
            "Vanilla adds dead and despawned bots to AICoreController's removal list and forgets to clear the list after removing them, pinning dead bot brains and players in memory for the whole raid and re-hashing them every frame.\n"
            + "Impact: RAM + CPU (especially valuable in long raids, wave spawners, and FIKA Headless servers).\n"
            + "Safety: Lossless bug fix. Default: ON.",
            78);

        // Wave 3A - Permanent home: Section 4 (Physics and Movement -> alongside/inside OptimizeCombatPhysics)
        SkipDeadMovementRaycast = BindAdvanced(config, SectionExperimental,
            "Remove unused bot and player ground raycast", true,
            "Removes a dead per-frame downward Physics.Raycast in SimpleCharacterController.Move that writes a private _isAbsoluteGrounded flag read only by an unused step-up helper with zero callers.\n"
            + "Impact: CPU (eliminates ~1 dead raycast per active bot per frame; full win on Solo, FIKA, and Headless).\n"
            + "Safety: Lossless (all real ground, slope, and stair checks stay untouched). Default: ON.",
            70);

        // Wave 3B - Permanent home: Section 3 (Graphics, Textures, and Raid Fixes -> alongside DisableOtherMuzzleShadows)
        OptimizeMuzzleUpdates = BindAdvanced(config, SectionExperimental,
            "Gate distant muzzle fume and fix 58x indoor check", true,
            "Skips per-frame muzzle-fume position tracking on weapons far beyond the 10 m fume emission radius (using a staggered 20 m check buffer) and fixes a vanilla bug that ran global muzzle indoor attenuation once per weapon per frame instead of once per frame.\n"
            + "Impact: CPU + visual accuracy on healthy maps (disabled on FIKA Headless).\n"
            + "Safety: Lossless (nearby visuals within 10 m are identical; compatible with HollywoodFX and FIKA). Default: ON.",
            68);

        // Wave 3C - Permanent home: Section 5 (Memory and Stutter Reduction -> inside/alongside TrimVanillaFrameAllocs)
        SkipThirdPersonFovCoroutines = BindAdvanced(config, SectionExperimental,
            "Skip no-op third-person weapon FOV coroutines", true,
            "Stops third-person bots and characters from spawning ~1,800+ end-of-frame WaitForEndOfFrame coroutines per second that only check an already-1.0 ribcage scale, while keeping first-person scaling and FreeCam/Spectator transitions untouched.\n"
            + "Impact: CPU + memory (cuts ~0.13 MB/s churn and coroutine scheduler overhead; skipped on FIKA Headless).\n"
            + "Safety: Lossless (compatible with FOVFix, FreeCam, and Spectator). Default: ON.",
            66);

        // Wave 3D - Permanent home: Section 5 (Memory and Stutter Reduction -> inside/alongside TrimVanillaFrameAllocs)
        OptimizeBotAndQuestAllocs = BindAdvanced(config, SectionExperimental,
            "Remove quest, NVG check, and movement median allocations", true,
            "Replaces allocation-heavy LINQ and yield-iterator loops in quest item counting, bot night-vision checks, 1-second quest condition checks, and movement slope rolling averages with plain allocation-free loops.\n"
            + "Impact: Memory + CPU (~0.50 MB/s less main-thread garbage churn; active on Solo, FIKA, and Headless).\n"
            + "Safety: Lossless (exact same results and floating-point precision). Default: ON.",
            64);

        // Wave 3E - Permanent home: Section 4 (Physics and Movement)
        OptimizeStationaryTriggerSearch = BindAdvanced(config, SectionExperimental,
            "Skip redundant stationary trigger-searcher passes", true,
            "Skips the unchanged enter/exit diff pass on bots that have not moved since the last trigger scan (while still firing stay callbacks every frame) and removes unused 10-second Stopwatch timer calls on the non-yielding default trigger searcher.\n"
            + "Impact: CPU (small steady savings on stationary bots; all gameplay triggers including bushes, mines, barbed wire, and trains remain 100% active).\n"
            + "Safety: Lossless (active on Solo, FIKA, and Headless). Default: ON.",
            62);

        // Wave 4A - Permanent home: Section 1 (Engine Core Optimizations)
        FastUnityPlayableTraversal = BindAdvanced(config, SectionExperimental,
            "Speed up native animation graph traversal", true,
            "Replaces Unity's cache-miss-heavy PlayableGraph traversal and AnimationPlayable pre-processing loops with prefetched native C kernels that handle plain animation clip leaves inline and skip proven no-op virtual calls.\n"
            + "Impact: CPU (~0.2-0.3 ms/frame main thread, ~1.3-1.6 ms/frame across CPU cores; huge on 4-6 core CPUs and FIKA Headless).\n"
            + "Safety: 100% bit-exact (zero Animator throttling or skipping; every animation evaluates at full rate). Default: ON.",
            55);

        // Wave 4B - Permanent home: Section 1 (Engine Core Optimizations)
        FastUnityPhysxShapeChange = BindAdvanced(config, SectionExperimental,
            "Prefetch native physics shape interaction scans", true,
            "Fuses PhysX's ShapeSim transform-change interaction iterator into a single native C kernel with 5-ahead pointer prefetching to reduce main-thread cache stalls when syncing animated bot bone colliders.\n"
            + "Impact: CPU (~0.15-0.25 ms/frame main thread in bot-heavy raids; full win on Solo, FIKA, and Headless).\n"
            + "Safety: 100% bit-exact (stateless drop-in replacement). Default: ON.",
            53);

        // Wave 4C - Permanent home: Section 1 (Engine Core Optimizations)
        FastUnityStackAllocator = BindAdvanced(config, SectionExperimental,
            "Remove redundant locks in native thread-local stack allocator", true,
            "Replaces five redundant CPU-wide atomic LOCK instructions and a redundant virtual size call in Unity's strictly thread-local StackAllocator<0> with plain aligned updates.\n"
            + "Impact: CPU (~0.16-0.20 ms/frame across all threads during animation, culling, and rendering; active on Solo, FIKA, and Headless).\n"
            + "Safety: 100% bit-exact on x86-64. Default: ON.",
            51);

        // Wave 4D - Permanent home: Section 1 (Engine Core Optimizations)
        FastUnityAnimatorBehaviours = BindAdvanced(config, SectionExperimental,
            "Speed up native animator behaviour dispatch and blend counts", true,
            "Eliminates per-call heap allocations and eager scripting-wrapper locking inside Unity's Animator::FireBehaviours (while running every C# OnStateMove/OnStateUpdate callback identically) and vectorizes blend-tree active-child counting with SSE2/AVX2.\n"
            + "Impact: CPU (~0.12-0.16 ms/frame main thread, ~0.22-0.30 ms/frame across cores; active on Solo, FIKA, and Headless).\n"
            + "Safety: 100% bit-exact (zero C# callback changes). Default: ON.",
            49);

        // Wave 5A - Permanent home: Section 1 (Engine Core Optimizations)
        FastUnityIcalls = BindAdvanced(config, SectionExperimental,
            "Speed up Unity scripting bridge calls", true,
            "Replaces the nine hottest Unity C#-to-C++ bridge wrappers (Component.transform, Component.gameObject, GameObject.transform, Behaviour/Collider/Renderer.enabled, and Transform position/rotation/hasChanged calls) with lean leaf fast paths that drop bogus stack write-barriers and redundant double wrapper lookups while keeping full back-pointer verification and exact vanilla error fallbacks.\n"
            + "Impact: CPU (~0.40-0.55 ms/frame main thread in combat; active on Solo, FIKA, and Headless).\n"
            + "Safety: 100% bit-exact (any null, destroyed, weak, or uncached wrapper falls back to vanilla). Default: ON.",
            47);

        // Wave 5B - Permanent home: Section 1 (Engine Core Optimizations)
        FastMonoArrayAndCopy = BindAdvanced(config, SectionExperimental,
            "Speed up Mono Array.Clear and struct copies", true,
            "Adds zero-barrier leaf fast paths in mono-2.0-bdwgc.dll for System.Array.Clear (removes per-call TLS lookup, unmodified handle-stack lock barrier, and scalar 8-byte zeroing loop) and mono_gc_wbarrier_range_copy (inlines <=64 B managed struct copies and read-before-CAS dirty-page checks instead of calling CRT memcpy).\n"
            + "Impact: CPU (~0.18-0.22 ms/frame main thread in combat; active on Solo, FIKA, and Headless).\n"
            + "Safety: 100% bit-exact (exact GC write-barrier and aligned zeroing semantics; falls back to vanilla for edge cases). Default: ON.",
            45);

        // Wave 5C - Permanent home: Section 4 (Physics and Movement) / Section 3 (Graphics, Textures, and Raid Fixes)
        OptimizeCombatLoops = BindAdvanced(config, SectionExperimental,
            "Skip dead-bot late updates, redundant audio & mag loops", true,
            "Stops truly dead AI corpses from running Player.LateUpdate, ComplexLateUpdate, FixedUpdate, and the never-stopped LateFixedUpdateRoutine coroutine, makes AI FakeCallbackCoroutine event-driven, skips unchanged MetaXR spatializer FMOD parameter writes (client only), skips unchanged SpringMagazineVisual cartridge scans, and short-circuits BasePlayerCulling ballistic angle checks when already visible.\n"
            + "Impact: CPU (~0.25-0.50 ms/frame in mid/late combat; local player, FIKA Revive downed players, corpses, and active audio remain untouched).\n"
            + "Safety: Lossless (active on Solo, FIKA, and Headless; audio spatializer cache auto-skips on Headless). Default: ON.",
            43);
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

    private static void HideRangePercent(ConfigEntryBase entry)
    {
        if (entry.Description?.Tags == null)
            return;
        foreach (object tag in entry.Description.Tags)
        {
            if (tag is ConfigurationManagerAttributes attrs)
            {
                attrs.ShowRangeAsPercent = false;
                break;
            }
        }
    }
}
