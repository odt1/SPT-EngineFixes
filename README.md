# SPT-EngineFixes

<p align="center">
  <img src="media/logo.jpg" alt="EngineFixes" width="400">
</p>

Clean-room, MIT-licensed client engine performance and bugfix plugin for SPT 4.1.6 (`EscapeFromTushonka.exe`).

**EngineFixes** focuses exclusively on verified and measured, lossless or tightly bounded Tushonka 𝓭𝓮𝓮𝓹 𝓯𝓻𝓲𝓮𝓭 engine, rendering, culling, shadow, physics, allocation, garbage-collection, and menu/UI optimizations. Zero graphics degradation, moar FPS (plus ~25% on my end, but YMMV), better CPU and GPU utilization, less bugs. Highly compatible with core community mods. Made with [science™](https://github.com/odt1/SPT-Telemetry), not vibes.

> [!TIP]
> Don't skip turning **MIP Streaming** ON in the game's `Settings -> Graphics` menu (SSD/NVMe recommended; see the [Practical Troubleshooting Guide](#practical-troubleshooting-guide) for VRAM texture-quality tiers) - for example, it saves ~5-6 GB VRAM on *Streets* with **High** textures.

Third-party user report:
![User report](media/report.jpg)

## Select highlights that were fixed, buckle up:

- Brute-forcing ~200,000 shadow-casting objects every call in the game's `MainThread` to draw a table in an apartment 2 km away from you is *quite* a creative decision from a realism standpoint, but I'm just a casual, what do I know. You needed to scan only 149 btw.
- The scripting runtime stuffed thousands of completely unrelated generic types into just 4 hash buckets while starting up, burning ~27 seconds of pure CPU spinning through collisions before the game window even opened - and then double-parsed a 19.5 MB item database while linearly re-scanning 54 JSON converters on every single field. Fixed both and cut cold boot by ~41% (`78.3 s -> 45.8 s` on a 171-mod install).
- You thought that your bleeding-edge CPU with AVX2/SSE2 instructions would help you get more out of Tushonka? Well, *now* it will.
- Some *unnamed-game-company* didn't bother managing the BTR driver's intrusive thoughts about jumping over literally every fence in the whole digital world every frame. Now he is properly medicated. (And your own PMC also stopped firing 41 raycasts per frame into completely flat ground just to verify it isn't a vaultable fence.)
- The garbage collector was slamming the emergency brakes across your entire CPU every single time a piece of data moved millions of times a second, just to put a sticky note on it saying "check this later" - even when the sticky note was already there. Taught it how to read.
- The sun in Tushonka is a true tryhard - it forced the engine to re-paint 68,478 distant shadows onto a massive 4K canvas every minute on an infinite loop. While remaining stationary. Gave it a calendar and told it to take a nap.
- Every time a thread waited on a Unity job, it ran `strlen` + `boot.config` lookup + `sscanf` + `double` division inside the job-wait spin loop on every single wait (~4-8% of the `MainThread`) looking for a `"job-system-wait-spin-time-ns"` value. The value was never there.
- Bots are very heavy to run in Tushonka!!1! True, especially when they bash their dumb invisible heads against world origin `(0, 0, 0)` every frame saturating the physics loop.
- Every single spent shell casing bouncing around in a scav shootout 180 meters away was still simulating full raycast bounce physics so it could authentically ricochet off a curb. Realism.
- Even 20 minutes deep into a raid, the hidden background videos were still silently decoding the entire time, just in case you missed the main-menu vibes. Pause was issued.
- Stopped compiling Linux from scratch every time you open a trader or click around your stash. There was an O(N²) listener, just saying.
- Every single frame, your PMC was allocating fresh memory just to check whether an underbarrel grenade launcher had magically sprouted onto your rifle since the last frame. Spoiler: it hadn't.
- Unity was running heavy square-root math across 125,000 props on Streets to calculate exact camera distances - including ones marked invisible. Banned trigonometry for ghosts.
- The HUD acted as an OCD interior designer: 80% of the time, it forced Unity to tear down the entire UI and re-measure every pixel on your screen - only to put every icon back in the exact same spot... 4-byte fix.
- Bleeding, death fade, heat distortion, and grayscale full-screen post-FX shaders happily kept running even when you were healthy, alive, and not standing in fire. Made them not.
- Thermal scopes flipped volumetric lighting off - except the volumetric renderer forgot to check the switch, ran the entire depth downsample and light pass anyway, and threw the result in the trash.
- Apparently, texture streaming in Tushonka was configured by flipping a coin on every single rifle part. AND thanks to a native Unity bug, if a scav 150 meters away happens to be holding the same optic as the one pressed literally against your eyeball, the engine overwrites your gun's distance with his - deciding "oh cool, this scope is a block and a half away, delete its textures first." *Tactical wireless texture theft.*
- On top of that, turning on `MipStreaming` left a Unity debug flag switched on that threw textures out of VRAM the second you turned your head, gave modern GPUs a 2016-era 1 GB budget, and blurred weapon icons and inspect previews every time an icon refreshed. *Next-gen photorealism.* Fixed and modernized the whole stack (including the Unity engine bug). In short - you can now actually play with **High textures ON and MipStreaming** and not explode your PC. (The game's own `MIP Streaming` checkbox in Graphics settings stays the master switch - turn it ON in-game for the ~5-6 GB VRAM savings, and EngineFixes handles the budget, staging buffer, and disk queue automatically.)
- Before drawing a frame, Unity checked whether every light in the map had moved - and then re-checked three more times in the exact same frame, just in case a bolted-down streetlamp decided to go for a walk in the last 0.002 milliseconds.
- And the best part? The moment you look through a scope, the game proudly ran that *exact same* 200,000-object shadow scan mentioned above *twice* per frame. For **extra** realism.

> [!NOTE]
> Boring and serious complete list of changes is below in Details:
> 
<details>


### 1. Engine Core Optimizations (CPU)

Low-level speedups inside the game's core engine binaries (`UnityPlayer.dll` and `mono-2.0-bdwgc.dll`) using modern CPU vector instructions (AVX2/SSE2). Exact build hashes and target bytes are verified before patching; anything that does not match is safely skipped with zero visual or gameplay changes.

- **Speed up script reflection type lookup**: Replaces the scripting runtime's colliding internal type hash function in place with a balanced spread and caches Harmony's `AccessTools.TypeByName` lookups per assembly-load generation (applied before other mods start by the companion zero-IL preloader `BepInEx/patchers/ODT-EngineFixes.Preloader.dll`), cutting cold-boot reflection overhead by ~25+ seconds on heavily modded installs.
- **Speed up script memory tracking**: Checks whether a memory region is already marked for cleanup before taking a CPU-wide lock (applied early by the companion preloader before mods start), and removes dead checks that never trigger in this engine build.
- **Speed up script runtime method and table lookups**: Accelerates the scripting runtime's internal concurrent hash-table lookups and method-invoke dispatch checks with lean leaf fast paths across main and background worker threads.
- **Skip unused script thread checks**: Returns immediately from four empty thread-pausing checkpoint stubs for a mode this Windows engine build does not use.
- **Speed up engine visibility and AI obstacle loops**: Vectorizes visibility scans, removes thread locks on animation script checks, reads light counts directly, fast-skips stationary AI pathing obstacles while moving doors and obstacles still update immediately, and reorders hot culling and shadow-kernel loops for better CPU cache locality.
- **Speed up object detail distance math**: Replaces the detail-distance scan with a cache-prefetched AVX2/SSE2 native batch kernel that skips hidden object groups in bulk and avoids slow square-root distance calculations across tens of thousands of props while preserving the same detail levels (sqrt-free squared-distance math).
- **Speed up material and shader lookups**: Searches material property lists 8 at a time with AVX2/SSE2 and removes CPU memory-forwarding stalls across rendering and background worker threads.
- **Speed up active light scanning**: Scans map lights 4 at a time and eliminates three redundant per-frame light position checks.
- **Stop unnecessary HUD layout rebuilds**: Checks whether a UI element actually moved before marking it for redraw (~80% of HUD updates), skips redundant dirty-rect walks, and deduplicates redundant multi-pass canvas layout work.
- **Cache engine thread wait timer, work-stealing & job worker threads**: Reads the job-wait spin duration once at startup instead of re-reading and parsing `boot.config` on every wait (burning 4-8% of main CPU thread time), removes redundant x86-64 work-stealing fences, fast-paths empty job lanes, adds auto-tuned bounded idle spin (`Background worker idle spin time in microseconds (-1 for auto, 0 for off)`, auto-off on 4-core CPUs, menus, Alt-Tab, and Headless) to cut OS wakeup latency during raid bursts, and exposes live-tunable spin time (default `-1` = `500 us`; try `0-50 us` on 4-core CPUs) and background CPU worker thread count (`0` = auto).
- **Speed up texture streaming distance and combine loops**: Fixes Unity's native texture-distance overwrite bug, skips dead matrix work, and replaces Unity's texture-streaming renderer-update and combine loops with cache-tiled AVX2/SSE2 kernels (independently toggleable in Advanced settings).

### 2. Visibility, Lighting, and Shadows (CPU + GPU)

Skips wasted work on off-screen, hidden, and out-of-range props, lights, and shadows while keeping nearby visuals, visible shadows, and zoomed scopes intact.

- **Raid-start optimization aggressiveness (initial deliberate lags)**: Controls how aggressively EngineFixes pre-caches its one-time distant detail and shadow optimizations right after spawning (`Aggressive` default: front-loads pre-caching into the first ~5-8 seconds so full FPS kicks in before leaving spawn, then switches to smooth pacing mid-raid; `Balanced`: ~9-14 s; `Smooth`: ~15-24 s for gentler spawn frames).
- **Skip detail updates for distant and off-screen objects**: Partitions static map objects into a grid and skips per-frame detail math for objects behind you or far past view/shadow range while preserving visible shadows and zoomed scope views.
- **Speed up visibility and light range checks**: Rewrites the internal visibility manager to process only objects whose state actually changed and spreads distant light range checks cleanly across frames.
- **Speed up map light and lamp updates**: Replaces slow per-frame scanning of every map light and breakable lamp with compact fast lists that skip unchanged lights, and caches steady-state area-light rendering command buffers instead of rebuilding them every frame.
- **Skip out-of-range hidden shadow meshes**: Disables invisible shadow-only helper meshes while outside your Shadows Visibility distance (or on unused layers) and re-enables them smoothly before you get close, plus an optional tiny shadow-helper cutoff (default `0.5 m`; set `0` for 100% vanilla clutter shadows).
- **Pause distant terrain shadow redraws when still**: Pauses the continuous ~68,000-object 4K distant horizon shadow rebuild loop once warmup completes until you move far enough (default `120 m`) or the sun moves enough (default `2.0 deg`).

### 3. Graphics, Textures, and Raid Fixes (CPU + GPU + VRAM)

Graphics bug fixes, wasted GPU pass skips, memory leak fixes, optional material-order sorting and bot muzzle-shadow trims, and a complete Texture MipStreaming overhaul.

- **Fix and modernize Texture MipStreaming**: Strictly honors the game's own `MIP Streaming` checkbox in Graphics settings (completely dormant when OFF). Replaces tiny 1-3.8 GB hardcoded map budgets with VRAM-aware auto sizing (default `55%` VRAM, floored above non-streaming textures + 1-2.5 GB adaptive headroom with dormant-texture relief on 10-16+ GB discrete GPUs, capped safely from live DXGI VRAM budget up to `88%` physical VRAM, `80%` fallback, and `50%` system RAM on unified-memory APUs/handhelds including Steam Deck/Linux DXVK), stops discarding cached textures on head turns (toggleable in Advanced for tight 6-8 GB GPUs), provides a live DXGI toggle (with live budget numbers logged every 5 minutes) and manual budget override, fixes the native Unity engine bug where distant bots overwrote your held weapon's texture priority, pins your held weapon/attachments/hands at full detail, sharpens GPU-instanced grass, rocks, windows, and distant impostors, fixes blurry item icons and Inspect window pops, fixes upscaler mip bias with optional world and scope sharpness offsets, fixes decal quadtree crashes and leaks, and automatically manages the RAM staging buffer (`32/64/128 MB` by system RAM, manual cap `16-256 MB`) and disk read queue (`1024`; try `256-512` on HDD/microSD) with `0 = Auto` overrides in F12. Saves ~5-6 GB VRAM on Streets with High textures.
- **Pause hidden main-menu background videos in raid**: Pauses hidden animated main-menu video players while you are in raid and resumes them when returning to menu.
- **Skip off-screen ambient lighting and fix raid leaks**: Skips ambient lighting setup on non-drawing cameras, fixes bot visual reference leaks, cleans up stale spawn delay timers, puts landed airdrop physics bodies to sleep, clears post-raid airdrop and plane sync state to prevent unload crashes, stops delayed post-death weapon swaps that leave floating guns or bot errors, and guards Hideout and spectator decal/scope warmup null-reference bugs.
- **Skip inactive screen effects and finished shadow blends**: Skips fullscreen post-processing passes (bleeding overlay, death fade, grayscale, heat distortion) while their intensity is zero, trims idle per-frame render-pass overhead (thermal, night-vision, chromatic, and empty post-FX steps), and stops sampling two distant shadow maps once a transition finishes.
- **Disable hidden backup scope camera and fix black lens bug**: Disables the unused duplicate scope camera kept alive in the background, prevents broken or loose-loot weapon optics on the ground from hijacking the active scope camera, and prevents black-lens state glitches when switching sights or scopes.
- **Use minimal 1-pass depth prepass for magnified scopes**: Replaces the extra full-scene scope depth setup with a lean single-pass prepass when looking through magnified optics, cutting scoped CPU and draw-call overhead with identical scope visuals.
- **Skip unused light beams and fix scope lighting textures**: Skips volumetric light passes when turned off (such as in thermal scopes) or when zero light beams intersect your view, and stops scope cameras from allocating unused textures or destroying shared ones.
- **Optimize 3D object sorting for**: Chooses whether the main raid camera sorts solid world objects for `CPU` (default: grouped by material/shader to cut render-state switching on modern desktop GPUs) or `GPU` (vanilla front-to-back depth sorting for weaker or fill-rate-bound GPUs).
- **Disable shadows on other characters' muzzle flashes**: Keeps muzzle flash glow and light illumination intact while disabling real-time shadows cast by bots' and other characters' gunfire (your own gun is untouched).
- **Cache sky cloud drawing commands**: Reuses sky-cloud camera command lookups instead of searching every frame, refreshing automatically when resolution or graphics quality changes.
- **Fix stuck decal textures and failed item icon renders**: With MipStreaming ON, re-copies wall/floor decal texture-array slices once their full-resolution texture is loaded (decals copied while still low-res otherwise stay blurry or solid for the whole raid), and clears a failed item icon render from the icon cache so it renders again instead of staying a permanent loading icon.
- **Apply texture quality as a mipmap limit while MipStreaming is on**: Vanilla drops the texture quality limit to full resolution whenever MipStreaming is ON, so Medium/Low stop shrinking textures that cannot stream (~5 GB on *Streets*). Keeps the game's own limit instead; streaming textures are unchanged (the held weapon and DLSS/FSR sharpening cannot go below the limit, and icons rendered under it are not saved to the game's icon cache). Measured on *Streets* (Medium, by FuckThisLoadingScreen): peak VRAM `15 GB -> 10.8 GB`.
- **Mark item and weapon textures as streamable (restart required)**: Many item and weapon files ship streaming-capable textures with streaming turned off. Flags them as streamable in memory while they load (files on disk are never touched), using a small background-built index in `BepInEx/cache/ODT-EngineFixes/`; anything not indexed or unreadable loads exactly as vanilla. Measured on *Streets* (High, by FuckThisLoadingScreen): peak VRAM `14.5 GB -> 13.6 GB`.

### 4. Physics and Movement (CPU)

Collision search improvements, vaulting bug fixes, combat physics trims, and an opt-in raid physics cap.

- **Use finer map collision grid**: Divides the map's collision search area into a finer `16x16` grid on raid load so bullets, bots, and movement test far fewer unrelated nearby shapes with identical hit registration.
- **Skip unused collision trigger checks**: Disables unused physics trigger overlap checks between hit-collider layers, automatically detecting any installed mod that listens to physics triggers and disabling itself safely if needed.
- **Fix excessive vaulting obstacle scans**: Guards non-local players from running local auto-vault checks, eliminates ~41 wasted flat-ground obstacle scans per frame, stops scanning while airborne/prone/standing still, fixes a stuck vault key after Alt-Tab, and limits auto-vault scans to `20 Hz` (configurable). Automatically yields if `BetterClimbing` is installed.
- **Fix dead bot colliders, laser spam, and BTR physics**: Ignores disabled bot collision shapes parked at world origin `(0, 0, 0)`, limits spent shell casing ground-bounce physics to `25 m` (configurable, `0` = vanilla), caches laser lookups and throttles distant non-local lasers, and reduces out-of-view BTR ground-height checks.
- **Limit raid physics simulation to 60 Hz** *(opt-in, OFF by default)*: Does not cap FPS; holds raid physics at a steady 60 steps/sec whenever FPS is above 60 instead of stepping every rendered frame, passing straight through below 60 FPS.
- **Release the parked BTR from physics** *(on by default)*: Vanilla registers the BTR's suspension body each time it starts driving and never unregisters it, so a parked BTR keeps `Physics.Simulate` running. This unregisters it on each stop. Lossless. Woods only (Streets never enables suspension). Runs on every machine, including FIKA clients.
- **Skip BTR suspension bobbing (Streets behaviour on every map)** *(on by default)*: Vanilla switches on a sprung suspension body on Woods while the BTR drives. This never switches it on, so the body stops bobbing. Driving, passengers, turret and hits are unchanged. In a Woods raid the physics step was active on `9%` of frames instead of `35%`, and `Physics.Simulate` dropped from `~1.1` to `~0.25 ms` per frame. Applies from the next departure. Runs on every machine, including FIKA clients.
- **Stop planted tripwires from running physics** *(on by default)*: Vanilla registers every planted tripwire (a Partisan boss can plant up to `~30`) for the raid, which keeps `Physics.Simulate` running on most frames. This unregisters armed wires and checks player and bot walk-ins itself each frame, then calls the game's own tripwire trigger handling, so bot ignore chance and FIKA authority stay vanilla. Measured on Customs: `26` wire entries, physics step active on `69.9%` of frames before. Doors and other animated non-player objects no longer trigger wires unless something else runs the physics step; loot, grenades and ragdolls still do. Runs on clients too.
- **Fix bots falling through the map after your corpse is looted** *(on by default)*: If you die holding an item and someone loots it from your corpse, the game stops syncing transforms to physics for the rest of the raid, and bots sink and fall through the map. This keeps the per-frame sync running, at the same cost as while alive. Disabled on FIKA Headless.
- **Smooth first-person weapon sway between 50 Hz ticks** *(on by default)*: Vanilla computes first-person sway, recoil, breathing, bob and wall pullback at a fixed `50 Hz`. This blends between ticks for your own first-person view (normal, mounted and stationary weapons, in raids and the Hideout Shooting Range); the simulation is unchanged. No measurable CPU cost, but it adds up to `~20 ms` of latency to those effects. Disabled on FIKA Headless.

### 5. Memory and Stutter Reduction (CPU + RAM + Frame Pacing)

Cuts per-frame throwaway memory, pre-compiles game and mod scripts in the menu to stop first-encounter raid stutters, and provides optional mid-raid garbage collection control.

- **Pause memory GC cleanups in raids (stops stutters, high-RAM PCs, >32GB, 64GB if modded)** *(opt-in, OFF by default)*: Keeps automatic garbage collection paused during raids to eliminate mid-firefight GC stutters on 64 GB RAM (or light 32 GB installs; keep OFF on 16 GB, heavily modded 32 GB installs near capacity, or alongside other GC/RAM-cleaner mods), protected by a built-in RAM check, a RAM-growth safety valve (default `4 GB`), and optional incremental inventory cleanups (default `512 MB` min growth, `45 s` cooldown, starting with a `20 ms` slice and finishing in tiny `8 ms` slices while Inventory stays open). Always restores normal GC on raid exit.
- **Prewarm compiled game scripts in menu**: Remembers which game and mod scripts compiled in earlier sessions and pre-compiles them in small slices while you sit in the menu (default `4.0 ms/frame` budget, automatically boosted on 1 FPS FIKA Headless), prioritizing scripts that previously compiled on the main thread during raids so they no longer stall your first shots, bot spawns, or effects in raid. Automatically pauses during raids and while walking around the 3D Hideout (recording stays active so Hideout and raid methods are still learned), skips patched methods and lazy static initializers, saves its cache asynchronously off the main thread to `BepInEx/cache/ODT-EngineFixes/JitPrewarmMethods.tsv`, and performs a one-time read-only import of an existing standalone `FuckThisJIT` cache on first run. Turning **Record newly compiled scripts for future launches** OFF in Advanced detaches the native compile listener completely (`0%` overhead) while still prewarming everything already cached.
- **Reuse encrypted network connection buffers**: Reuses 16 KB HTTPS buffers in place when talking to the local SPT server instead of allocating fresh ones on every request.
- **Reuse empty mod overlay layout memory**: Resets and reuses untouched empty `OnGUI` layout groups in place to reduce continuous per-frame memory churn from installed mods.
- **Coalesce async log flush timers**: Coalesces redundant per-message async log flush timers into a single lightweight schedule to cut background timer allocations and wakeups.
- **Remove redundant per-frame memory allocations**: Eliminates small per-frame throwaway objects (underbarrel grenade launcher checks, empty string checks, ambient shadow helpers, Hideout/world ticks).
- **Fix leaked asset bundles and incomplete object pools**: Releases duplicate bundle references overwritten during concurrent loads, cleans up canceled or failed pools skipped on raid exit, disposes the zombie player pool alongside the main player pool, strips leftover corpse joints and rigidbodies before weapon/meds prefabs return to active pools, and guards pool teardown against missing parent objects and double-dispose errors.
- **Unload cached item and ammo pools after raids**: Unloads cached item and ammo pools cleanly on raid exit instead of keeping them across two additional raids, preventing multi-raid RAM and VRAM texture bloat across back-to-back raids (active on both client and FIKA Headless).

### 6. Menu and UI Performance (Menu/UI CPU)

Cuts max menu freezes by over 55% and drops menu memory churn by ~50-80%.

- **Speed up item ID parsing and trader category checks**: Replaces allocating 24-character hex parsing with a zero-allocation reader and an instant lookup table for trader categories.
- **Speed up loading item data from server**: Reads backend response envelopes in a single pass without building a throwaway JSON tree, caches JSON converter lookups per converter list (cutting `/client/items` load time by ~19% and `/client/dialogue` by ~57%), caches item property layouts, and reuses JSON data readers safely per thread when loading startup databases, stash, traders, and flea market results.
- **Fix wishlist slowdown when browsing many items**: Replaces the quadratic listener chain that froze large stashes and traders with a fast direct list.
- **Speed up item category and handbook lookups**: Walks parent Handbook categories with zero throwaway memory and caches non-matching lookups.
- **Speed up stash, flea, and trader filter tabs**: Caches type checks, indexes Handbook filter tabs for instant lookup, and skips redundant button refreshes.
- **Skip redundant trader and wishlist icon redraws**: Checks whether text, icon size, transparency, or visibility actually changed before rewriting it, and combines multi-pass visibility checks into one pass.
- **Speed up bag and rig size calculations**: Reuses a single scratch list with direct slot checks when hovering or dragging modded weapons, rigs, and foldable stocks.
- **Speed up UI event listeners in menus**: Upgrades five high-churn menu notifications (examine, selection, closing, screen resize, and general bindings) from slow list-copying chains to fast direct lists.

### 7. Troubleshooting and Benchmarks

- **Disable all fixes (A/B test)**: Live-disables every optimization (except pausing hidden menu videos) and restores vanilla engine code and settings for instant ON vs OFF FPS comparison or troubleshooting. Always resets to OFF on game restart.
- **Write detailed startup diagnostics to log**: Writes native patch addresses, build verification hashes, and MipStreaming budget details to `BepInEx/LogOutput.log` for bug reports.

### 8. Raid Loading and Bot Spawns

Removes avoidable waiting and repeated work while a raid loads, and bot-spawn stutter during the raid. Every setting restores vanilla when switched off, even in the middle of a load. No loading-time gain has been measured yet; these remove work rather than promise a number.

- **Raid job scheduler budget (ms per frame, 0 for vanilla)**: While a bot spawns, the game's job scheduler re-runs its queue several times per frame for up to half a frame, mostly re-checking whether the bot's files finished loading. Stops those repeat passes after `1.0 ms` per frame during raids (never while loading); the first pass and the game's own frame-time rules are unchanged, so leftover work only moves to the next frame. Not measured yet. Not used on FIKA Headless.
- **Background loading priority during raid load**: Raises Unity's background loading priority during initial game startup and while the map (and loot) loads (default `High (map and loot)`) and restores the previous value afterwards.
- **Raid loading frame limit (FPS, 0 for vanilla)**: Turns VSync off and loads at `240` FPS during initial startup (skipped on FIKA Headless) and raid map loads, then restores your frame limit and VSync (a limit you change during loading is kept).
- **Extra map scenes loading at once (0 for vanilla)**: Loads up to `2` additional scenes of each map part at the same time and activates each as soon as it is ready, keeping the first scene's order. **Use unbounded parallel scene loading (experimental)** is OFF by default.
- **Skip redundant raid loading work**: Skips requests for built-in scene files that do not exist as separate files, repeated whole-map bot zone searches while spawn points are created, per-asset frame yields during bundle name scans, 105 forced frame yields during startup shader registration, and logging-only forced memory cleanups inside both synchronous and async memory diagnostics.
- **Remove bot spawn waits and disk checks**: Cuts the fixed `500 ms` wait between initial bot profile batches to `1 ms` and stops a developer-only `DebugBotData.txt` disk check on every bot hostility check (1-3 ms per spawn).
- **Audio loading batch size (300 for vanilla)**: Reads `1200` baked audio records per frame while the map loads instead of `300`. Not used on FIKA Headless.
- **Sound clip loading**: Loads sound clips on Unity's background loading thread instead of stalling the frame on first play, and (default) preloads a weapon's sounds when the weapon is set up, before its first shot.

### 9. Experimental (Bot Perf Pass) (CPU + RAM + Stability, Preview)

Experimental 5-wave bot-heavy combat and core-engine optimization pass (`Enable experimental bot and core fixes`, ON by default for `0.33.0` playtesting; every sub-fix is live-toggleable and obeys `Disable all fixes (A/B test)`). Zero bot animation throttling, zero IK suppression, and zero AI behavior changes - once broadly playtested, verified toggles will graduate into Sections 1-5.

- **Guard against destroyed indoor trigger crashes**: Checks that indoor/outdoor trigger volumes are still alive before reading their transforms so map-rework mods that destroy donor triggers cannot throw null-reference errors that break indoor detection, bot hit reactions, or grenade cleanup.
- **Recover replacement indoor triggers on map reworks (opt-in)** *(OFF by default)*: When a map-rework mod destroyed donor triggers while spawning replacement trigger groups, hands control over to the live replacement triggers so indoor/outdoor audio and lighting keep working instead of falling back to all-outdoor.
- **Fix grenade, airdrop, prop, and corpse physics leaks**: Guarantees exploded grenades still delete themselves if blast damage throws, unregisters landed airdrops immediately (sweeping already-landed crates), unregisters sleeping infinite-lifetime clutter props, times out PKM ammo belts falling into the void, clears settled corpse ragdoll interpolation, and releases settled `DoorDash` dislodged-door bodies once they sleep - preventing `Physics.Simulate` from locking ON at 2-3 ms/frame for the rest of a raid.
- **Allow audited trigger mods (DoorDash, MapVariants, Icebreaker)**: Keeps `Skip unused collision trigger checks` active alongside three bytecode-audited mods whose trigger callbacks never depend on character hitbox bones (unknown trigger mods still auto-disable trigger pruning safely).
- **Speed up bot cover-point graph search**: Replaces the base game's O(N²) cover-search priority list, duplicate visited hash sets, 500-deep recursion, and per-node heap allocations with a flat value-type binary heap and generation-stamped visited array (bit-exact cover choice and tie-breaking; eliminates the #1 vanilla main-thread garbage allocator; full win on FIKA Headless).
- **Fix AI controller dead-bot memory leak**: Clears `AICoreController`'s dead/despawned bot removal list after removing entries instead of pinning dead bot brains in memory and re-hashing them every frame for the whole raid.
- **Remove unused bot and player ground raycast**: Eliminates a dead per-frame downward ground raycast in character movement that wrote an unused internal flag (~1 dead raycast per active bot per frame; full win on Solo, FIKA, and Headless).
- **Gate distant muzzle fume and fix 58x indoor check**: Skips per-frame muzzle-fume position tracking beyond the 10 m emission radius (with a 20 m staggered check buffer) and fixes a base-game bug that ran global muzzle indoor attenuation once per weapon per frame instead of once per frame (skipped on Headless).
- **Skip no-op third-person weapon FOV coroutines**: Stops third-person characters from spawning ~1,800+ no-op end-of-frame coroutines per second while keeping first-person scaling, FreeCam, and Spectator transitions untouched (skipped on Headless).
- **Remove quest, NVG check, and movement median allocations**: Replaces LINQ and iterator allocations in quest item counts, bot night-vision checks, 1-second quest condition ticks, and movement slope averages with zero-allocation loops.
- **Skip redundant stationary trigger-searcher passes**: Skips unchanged enter/exit diff passes on stationary bots (while keeping every stay callback and gameplay trigger 100% active) and removes unused 10-second timer probes on the default trigger searcher.
- **Speed up native animation graph traversal**: Replaces cache-miss-heavy native animation graph traversal and pre-processing loops with prefetched native C kernels that evaluate every animation at full 100% rate (huge multi-core and FIKA Headless win).
- **Prefetch native physics shape interaction scans**: Fuses PhysX's shape-transform interaction scan into a single prefetched native C kernel to cut main-thread cache stalls when syncing animated bot bone colliders.
- **Remove redundant locks in native thread-local stack allocator**: Replaces five redundant CPU-wide atomic locks and a virtual size call inside Unity's strictly thread-local stack allocator with plain aligned updates.
- **Speed up native animator behaviour dispatch and blend counts**: Eliminates per-call heap allocations and eager wrapper locking inside native animator behaviour callbacks (running every script callback identically) and vectorizes blend-tree child counting with SSE2/AVX2.
- **Speed up Unity scripting bridge calls**: Replaces the 9 hottest Unity C#-to-C++ bridge wrappers (`Component.transform`, `Component.gameObject`, `GameObject.transform`, `Behaviour`/`Collider`/`Renderer.enabled`, and `Transform` position/rotation/hasChanged) with bit-exact leaf fast paths that drop bogus stack write-barriers and redundant double wrapper locks while falling back to vanilla for any edge case.
- **Speed up Mono Array.Clear and struct copies**: Adds zero-barrier SSE2 leaf fast paths in the scripting runtime for `Array.Clear` and `<= 64 B` managed struct copies with read-before-CAS dirty-page checks.
- **Skip dead-bot late updates, redundant audio & mag loops**: Stops truly dead AI corpses from running per-frame `LateUpdate`/`FixedUpdate` and a never-stopped coroutine (leaving local players, FIKA Revive downed players, and lootable corpses untouched), makes AI callback coroutines event-driven, skips unchanged MetaXR spatializer FMOD writes (client-only), skips unchanged spring-magazine cartridge loops, and short-circuits redundant visibility ballistic angle checks when already visible.

</details>

> Want the full list of fixes, x86-64 code caves, safety guarantees, benchmarks, and build instructions? Head over to [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md).

## Credits

The BTR, planted tripwire, post-death transform sync, first-person sway fixes, raid loading, bot spawn delay fix, decal/icon recovery, texture-quality limit, streamable item texture, and menu JIT script prewarming features were folded in from **rootdarkarchon**'s **FuckThesePhysics**, **FuckThisLoadingScreen** and **FuckThisJIT**. Thank you my friend!🫡

---

Many ideas and research initially came from [**Smoothie**](https://sp-mod.com/mod/3132/smoothie) (HUGE thank you **morphox** for inspiration!) and cleanly re-implemented from binary/decomp ground truth from scratch (including fixing upstream issues) with **~10x** of custom new features and fixes bolted on top.

But, **Smoothie** shipped with **12 game-breaking bugs** (hard crashes, corrupted low-level engine patches, thread-sync bugs that scramble swapped data buffers, permanently bricked recycled weapons, corpses waking their ragdoll animation rigs back up, completely broken bot movement in `SAIN` and `ORBIT`, network crashes when exiting to the main menu, missing building boundaries turning whole structures invisible like a wallhack, and a garbage-collector leak that permanently traps dead object references) plus **17 major bugs** that account for *every single issue players have reported* - including broken bot AI that persists even after you turn off bot animation throttling.

**EngineFixes** has none of those.

## Disclaimer!

> [!WARNING]
> This is a highly experimental deep RE autopsy performed live on this running ~~mess of an~~ engine with extreme code modifications, in-memory binary patching and some assembly sprinkled on top. And while I tried to make it safe, test and optimize it to the best of my ability and *my* specific configuration, **IT IS EXPECTED** that some things might break for one reason or the other. Hit that issue button if it happens.
>
> Treat it as early **beta**.
>
> Try changing settings in `F12` menu, they are there for a reason. Run [Telemetry](https://github.com/odt1/SPT-Telemetry) alongside (it's *extremely* `~0.004 ms/frame` light) and attach a last 60-second Shadowplay-style recording report with `F10`. Thank you, we are besties now <3

## Installation and Config (F12)

1. If you previously installed **Smoothie**, remove `BepInEx/plugins/Smoothie` (or move it out of `BepInEx/plugins/`).
2. Extract the release archive into your SPT 4.1.6 root folder so `BepInEx/patchers/ODT-EngineFixes.Preloader.dll` and `BepInEx/plugins/ODT-EngineFixes/` (`ODT-EngineFixes.dll` + `EngineFixesNative.dll`) are in place.
3. Launch the game and enjoy free frames - all the safe defaults are already on out of the box. Also try enabling **Mip Streaming** in game graphics options, so you can tell your friends you downloaded free VRAM from the internet.
4. Press `F12` (BepInEx ConfigurationManager) to tweak things live without restarting:
   - **Standard view** keeps it clean: one master switch per optimization category plus the handful of high-impact knobs you might actually care about (`Background CPU worker threads (0 for auto, best for most PCs)`, `Raid-start optimization aggressiveness (initial deliberate lags)`, `Fix and modernize Texture MipStreaming`, `Optimize 3D object sorting for`, opt-in `Limit raid physics simulation to 60 Hz`, opt-in `Pause memory GC cleanups in raids (stops stutters, high-RAM PCs, >32GB, 64GB if modded)`, `Prewarm compiled game scripts in menu`, `Raid job scheduler budget (ms per frame, 0 for vanilla)`, `Enable experimental bot and core fixes`, and `Disable all fixes (A/B test)` so you can toggle the entire mod off mid-raid and watch your FPS tank in real time).
   - **Advanced view** (check *Advanced settings* in ConfigurationManager) unlocks all 119 settings across 9 sections, individual fix toggles, and tuning sliders if you like tinkering.

> [!NOTE]
> **Upgrading from an older release**: Delete `BepInEx/config/com.odt.enginefixes.cfg` or reset your `EngineFixes` configuration in the `F12` menu if you want a completely fresh config file with the new labels and defaults (existing configs still load safely).

## ❗️LETHAL BOT ISSUES

You've all seen the video where look and turning speed, ADS overswing and other systems are directly bound to your FPS? Sooo...

I ran a full code audit of `EngineFixes 0.30.0` (*AGAIN*) and confirmed zero direct changes to bot aiming, ballistics, hitboxes, foliage/cover occlusion, or AI vision, and zero conflicts with `SAIN`, `COMET`, or `ORBIT`.

Instead, **higher FPS itself triggers real framerate-dependent bugs already sitting inside the base game and `SAIN 4.5.1`**❗️

At ~40-50 FPS those bugs stayed mostly hidden (or actually made bots slower than intended). Crossing **60-120+ FPS** turns them on all at once:

- **Moving Scavs lose their accuracy and aim-time penalties completely above 50-72 FPS** (base game bug, also triggered under `SAIN`).
- **Bots snap onto you and track your movement 2x-3.6x faster** (`SAIN 4.5.1` bug).
- **Bot weapon recoil resets 2x-3.6x faster** (`SAIN 4.5.1` bug; `COMET` fixes this for PMCs and AI Player Scavs, **not** regular Scavs).
- **Bots crouch, stand, and lean around corners 2x-3x faster** (base game + `SAIN 4.5.1` bug; again unpatched for regular Scavs in `COMET`).
- **Bots check line-of-sight on peeking body parts up to 1.8x more often** (`SAIN 4.5.1` coroutine timing).

---

For now, the best course of action for players would be:
- Raise global **Scatter Multiplier** (e.g., `+20%` to `+40%`) and **Aim Time / Faster CQB** multipliers slightly.
- Lower `SAIN`'s **Steering / Turn Smoothing** values (scale them down proportionally to your FPS increase, use A/B disable feature in `F12` menu to measure the FPS difference in realtime).
- Adjust `SAIN`'s target weights toward stomach/limbs from head/eyes.

---

Here is the [full technical report](docs/fps-bot-lethality-report.md), every finding should be obviously confirmed individually, but the whole picture stands.

## Practical Troubleshooting Guide

Almost every setting below can be toggled live in `F12` without restarting (check *Advanced settings* at the top of `F12` for individual sub-toggles):

- **Don't skip in-game `MIP Streaming`**: Check **MIP Streaming** in the game's own `Settings -> Graphics` menu (`MIP Streaming buffer size` and `disk usage` sliders are handled automatically). ***It is one of the highest-impact VRAM and smoothness upgrades in this mod (SSD/NVMe strongly recommended)***, just pick a **Texture quality** that matches your VRAM: **High** on **10-12+ GB GPUs** (~5-6 GB VRAM saved on *Streets*); **High** with **Lower texture resolution mode for Streets** ON (or **Medium**) on **8 GB GPUs** (*Streets* non-streaming textures and buffers alone eat ~6-8 GB on High before streaming even starts); and **Medium** (or **Low** on 4 GB) on **6 GB GPUs and handheld APUs**.
- **Step 1 - Is it even EngineFixes?**: Flip `Disable all fixes (A/B test)` ON (`7. Troubleshooting and Benchmarks`). If the glitch, stutter, or crash disappears right away, narrow it down using the category master switches (`1` through `6`, `8`, and `9`); if nothing changes, it's the base game or another mod. *(Always resets back to OFF on restart.)*
- **Reporting a bug cleanly**: Turn `Write detailed startup diagnostics to log` ON (`7. Troubleshooting and Benchmarks`, Advanced), reproduce the issue, and attach `BepInEx/LogOutput.log` (plus a last-60-second `F10` report from [Telemetry](https://github.com/odt1/SPT-Telemetry) for FPS or stutter issues).
- **Brief frame dips in the first ~5-8 seconds of a raid (by design)**: Right after spawning, EngineFixes intentionally front-loads its one-time distant detail and shadow pre-caching (`Raid-start optimization aggressiveness (initial deliberate lags)` = `Aggressive` by default under `2. Visibility, Lighting, and Shadows`, Standard view) so full FPS kicks in before you leave spawn, then automatically drops to smooth pacing for the rest of the raid. If you prefer gentler first-second frames (e.g. instant-spawn *Factory* runs), switch it to `Balanced` (~9-14 s) or `Smooth` (~15-24 s) - steady-state raid FPS is identical across all three.
- **Hard crash, Linux / Wine / Proton / Steam Deck, or ARM64 emulation (if you are insane enough)**: Native code caves and `EngineFixesNative.dll` work on Proton/Wine 8+. If anything crashes or misbehaves, turn `Enable core engine speedups` OFF (`1. Engine Core Optimizations`, Standard) first to restore every native binary patch in one click while keeping all managed fixes active (on ARM64 emulators, try `Cache engine thread wait timer` OFF in Advanced first). Unified-memory RADV/DXVK APUs are automatically capped at `50%` system RAM and implausibly low DXGI budgets automatically fall back to `80%` physical VRAM.
- **Lower FPS on laptops, 6-8 GB GPUs, or handhelds (Steam Deck / ROG Ally)**: Switch `Optimize 3D object sorting for` from `CPU` to `GPU` (`3. Graphics, Textures, and Raid Fixes`, Standard). `CPU` saves render-state overhead on modern desktop GPUs, while `GPU` restores front-to-back depth sorting and can improve FPS when you are GPU/fill-rate-bound.
- **CPU tuning (4-core laptops, 6-core CPUs, 16C dual-CCD X3D, Intel P+E, 240-360 Hz)**: Leave the game's own `Use only physical cores` (`Settings -> Game`) **OFF** on 4-6 core CPUs (and avoid Process Lasso core pins that starve Unity's background workers, local server, and AI mods). Try `Background CPU worker threads (0 for auto, best for most PCs)` at `6-8` on 16C dual-CCD X3D (keeps workers on CCD0) or `P-cores minus 1-2` on Intel hybrid CPUs if benchmarking. On 4-core CPUs/laptops running a local server, lower `Thread wait spin time in microseconds (negative for default)` (Advanced) to `0-50` (`Background worker idle spin time in microseconds (-1 for auto, 0 for off)` already auto-disables on 4-core CPUs, menus, Alt-Tab, and Headless; set `0` on laptops for battery/heat). On 240-360 Hz monitors feeling tiny streaming bursts, lower `MipStreaming texture upload time per frame (ms)` to `2`.
- **Blurry textures, VRAM spikes, or low-headroom warnings (with in-game `MIP Streaming` ON)**:
  - On tight **6-8 GB GPUs** (or 8-12 GB at 4K / OBS / heavy ReShade): lower `MipStreaming GPU memory share (percent)` to `45-50%`, set `Scope view texture sharpness offset` to `+0.5`, or turn `MipStreaming keep cached textures on camera turns` OFF (Advanced).
  - On **Linux / Proton / DXVK** or with **ReShade / RTSS / Special K** overlays if textures stay blurry despite free VRAM: turn `Automatic live MipStreaming VRAM budget (turn OFF if having Linux/overlay issues)` OFF (falls back to `80%` physical VRAM) or set `MipStreaming manual GPU memory budget (MB, 0 for auto)` (remembering *Streets* alone uses ~5 GB of non-streaming textures inside the same budget; live detected budget numbers are logged to `BepInEx/LogOutput.log` on activation and every 5 minutes).
  - On **HDD / microSD** (pop-in stutters): lower `MipStreaming max concurrent disk reads (0 for auto)` to `256-512`.
  - To isolate native vs managed MipStreaming fixes: toggle `Speed up texture streaming distance and combine loops` (Advanced) or `Fix and modernize Texture MipStreaming` (Standard).
- **Mid-raid GC stutters, high RAM usage, and `Automatic RAM Cleaner`**:
  - On **64 GB RAM** (or light 32 GB installs): enabling `Pause memory GC cleanups in raids (stops stutters, high-RAM PCs, >32GB, 64GB if modded)` (`5. Memory and Stutter Reduction`, Standard) eliminates mid-firefight GC stutters with an automatic heap-growth safety valve (`Force raid memory cleanup after RAM growth (GB)`, default `4 GB`; use `2-3 GB` on 32 GB RAM, avoid `> 8 GB` without inventory cleanup) and `Run small memory cleanups when opening inventory` ON. Requires `>= 25 GB` usable RAM (blocks 16 GB PCs and 24 GB UMA handhelds with a 4 GB GPU carveout); leave **OFF** on heavily modded 32 GB installs near capacity or alongside any other GC/RAM-cleaner mod.
  - Leave the game's own `Automatic RAM Cleaner` (`Settings -> Game`) **OFF** on 32-64 GB PCs - it does not run garbage collection; it trims Windows' working set on raid start and `Esc`, causing brief page-fault stutters right after closing `Esc`.
- **Brief lower menu FPS on first launch after startup**: While `Prewarm compiled game scripts in menu` (`5. Memory and Stutter Reduction`, Standard) finishes its one-time warmup pass in the menu, it spends up to `4.0 ms/frame` compiling cached scripts so raids do not hitch later (and pauses immediately during raids and 3D Hideout). Lower `Script prewarm menu frame budget (ms)` in Advanced to `1.5-2.0 ms` if you prefer smoother menu FPS while warming up, or toggle `Record newly compiled scripts for future launches` OFF once your cache is mature.
- **Object pop-in, missing shadows, flickering lights, or third-party camera/scope glitches**: Flip `Enable visibility, lighting, and shadow optimizations` (`2. Visibility, Lighting, and Shadows`, Standard) to confirm, then isolate in Advanced: `Skip detail updates for distant and off-screen objects` (pop-in), `Skip tiny shadow helper meshes below (meters)` set to `0` or `Skip out-of-range hidden shadow meshes` OFF (small clutter shadows), `Pause distant terrain shadow redraws when still` OFF (lagging far horizon shadows), or under `3. Graphics, Textures, and Raid Fixes` try `Disable hidden backup scope camera and fix black lens bug`, `Use minimal 1-pass depth prepass for magnified scopes`, `Skip unused light beams and fix scope lighting textures`, or `Skip inactive screen effects and finished shadow blends` OFF (scope/thermal/volumetric/post-FX glitches).
- **Weird movement feel, vaulting, BTR, or trigger-based mod not working**: Turn `Limit raid physics simulation to 60 Hz` (`4. Physics and Movement`, Standard) back **OFF** if high-FPS movement feels different. In Advanced: toggle `Skip unused collision trigger checks` OFF (or `Allow audited trigger mods (DoorDash, MapVariants, Icebreaker)` OFF under Section 9) if a custom trigger mod does not fire, raise `Auto-vault scan rate (checks per second)` (`30-40`) or toggle `Fix excessive vaulting obstacle scans` OFF for vaulting issues (auto-yields to `BetterClimbing`), or toggle `Fix dead bot colliders, laser spam, and BTR physics` OFF for BTR/laser quirks.
- **BTR suspension, parked BTR, planted tripwires, or bots sinking after a corpse is looted**: Turn the matching key OFF in `4. Physics and Movement` (Advanced): `Release the parked BTR from physics`, `Skip BTR suspension bobbing (Streets behaviour on every map)`, `Stop planted tripwires from running physics` (if a wire-triggered mod or door misbehaves; animated doors no longer trip planted wires, see the section 4 entry), or `Fix bots falling through the map after your corpse is looted`. First-person weapon wobble: `Smooth first-person weapon sway between 50 Hz ticks`.
- **Menu, stash, trader, or modded item icon freezes**: Turn `Enable menu, stash, and trader speedups` (`6. Menu and UI Performance`, Standard) OFF to confirm, then isolate `Speed up loading item data from server`, `Skip redundant trader and wishlist icon redraws`, or `Speed up UI event listeners in menus` in Advanced. If modded item icons hang while `MIP Streaming` is ON, also test `Fix and modernize Texture MipStreaming` OFF.
- **Raid load stuck, slow, or bot spawn stutters**: Turn `Enable raid loading and bot spawn speedups` (`8. Raid Loading and Bot Spawns`, Standard) OFF to confirm (works even mid-load). Then isolate: set `Raid job scheduler budget (ms per frame, 0 for vanilla)` (Standard) to `0`, and in Advanced set `Extra map scenes loading at once (0 for vanilla)` to `0`, turn `Skip redundant raid loading work` or `Remove bot spawn waits and disk checks` OFF, or set `Sound clip loading` to `Vanilla`.
- **FIKA Headless closing ~15 seconds after startup / Smoothie conflicts**: Keep the exact same EngineFixes version on Headless and every Client, add `"com.odt.enginefixes"` to `mods.optional` (or `mods.required`) in `fika.jsonc`, and remove `BepInEx/plugins/Smoothie` completely.
- **What EngineFixes intentionally never touches**: Bots freezing upright on death / unlootable corpses, bot AI brain/pathing bugs, and server/quest/loot errors - EngineFixes never patches bot animators, ragdolls, or AI logic, so look at AI/ragdoll/server mods first if you hit those.

## Compatibility

- **AI mods**: Built for full compatibility with `ORBIT` and `SAIN`. Apparently with no zooming bots issues.
- **FIKA**: [only a few select tests runs were made] Audited against `Fika.Core 2.4.7` and `Fika.Server 2.4.1`. Compatible out of the box with **FIKA Host**, **FIKA Peer Client** (including Revive/downed states and reconnects), and **Spectator/FreeCam** with zero extra companion DLLs (server admins can list `"com.odt.enginefixes"` under `mods.optional` in `fika.jsonc`). Automatically skips or yields when FIKA is present: BTR ground-snap throttling to preserve authoritative BTR sync, `Weapon.GetUnderbarrelWeapon` to FIKA's own hook, and first-person weapon texture pins when dead or spectating in FreeCam, and extends raid-loading timeouts for long ready-lobby waits.
- **FIKA Headless**: preliminary compatible (`Fika.Headless 1.5.3`). In my measurements headless client ran **~37% faster** internally with `EngineFixes` installed. Automatically disables GPU/rendering/GC modules while **keeping** the zero-IL preloader, native CPU caves (including Section 9's animation graph, PhysX shape-change, stack allocator, animator dispatch, Unity icall, and Mono Array.Clear/range-copy kernels), reflection type-hash/lookup cache, physics and entity leak guards, bot cover-search and allocation fixes, dead-AI combat loop trims, vaulting, raid leak fixes, menu script prewarming (with an automatic larger per-tick slice for Headless's 1 FPS idle menu and a longer shutdown flush budget for auto-restarting Headless hosts), and JSON/deserialization speedups active; `8. Raid Loading and Bot Spawns` stays active on Headless (including `HeadlessGame.LoadLoot` priority) except the startup frame cap, job scheduler budget, and audio loading (`AudioLoadingBatchSize` / `SoundClipLoading`), while client-only visual/audio hooks (Section 3 MipStreaming/optic/render-pass fixes, `KeepTransformSyncAfterDeath`, muzzle fume, third-person FOV coroutines, and MetaXR audio caching) auto-disable on Headless. BUT, I tested with **only** `SAIN+ORBIT` installed, and since **anything** can trip headless… _Let’s just hope for the best._ In short - try it out, be careful and report. Server mod-list note: ***ALL PLAYERS MUST HAVE THE EXACT SAME ENGINEFIXES VERSION***. If your server populates `client.mods.required` or `client.mods.optional` in `fika.jsonc`, add `"com.odt.enginefixes"` to `mods.optional` (or `mods.required`) and keep the exact same EngineFixes version on Headless and Clients, otherwise FIKA's mod verifier will silently close Headless ~15 seconds after startup.
- **Companion client mods**: Composes cleanly with community mods `ozen.Foldables`, `tarkin.doordash` (bytecode-audited `HitCollider` trigger compatibility plus automatic release of sleeping dislodged-door physics bodies so breached doors cannot lock `Physics.Simulate` ON for the rest of a raid), `EuroDollarsrublesconverter`, `CaliberUnderName` (those were the only ones that needed specific workarounds on my 100+ client modlist).
- **Other**: `VRAM Cleaner`, `SPT Speedups`, all **matsix** mods. `RaidMenuCleanupFix` is fully compatible (complementary when `Pause memory GC cleanups in raids (stops stutters, high-RAM PCs, >32GB, 64GB if modded)` is OFF; harmless and redundant when ON). With `The Bot Loading Freeze Fix` installed, EngineFixes leaves the spawn-point bot zone lookup to it and keeps its other loading fixes. For `Brighter Interiors` disable `Remove redundant per-frame memory allocations`.
- **Dark's F-This Series**:
    - BUILT-IN (auto-disabled at startup; safe to delete standalone copies):
        - F-ThisLoadingScreen: Its loading, bot-spawn and texture features now ship in EngineFixes (sections 3 and 8). If standalone F-ThisLoadingScreen is still installed, EngineFixes automatically disables and unpatches it at startup so EngineFixes' updated code runs cleanly (failing closed if teardown fails); you can safely delete `BepInEx/plugins/FuckThisLoadingScreen`.
        - F-ThesePhysics: Its BTR, tripwire, post-death transform sync, and first-person sway features now ship in EngineFixes (section 4). If standalone F-ThesePhysics is still installed, EngineFixes automatically disables and unpatches it at startup so EngineFixes' updated code runs cleanly (failing closed if teardown fails); you can safely delete `BepInEx/plugins/FuckThesePhysics`.
        - F-ThisJIT: Its menu script prewarming now ships in EngineFixes (section 5, folded into `EngineFixesNative.dll` with automatic one-time import of your existing `BepInEx/config/FuckThisJIT/cache/methods.tsv`). If standalone F-ThisJIT is still installed, EngineFixes automatically disables and unpatches it and silences its native recording flags at startup; delete `BepInEx/plugins/FuckThisJIT` to also remove its idle native profiler DLL from startup.
    - FULLY COMPATIBLE:
        - F-TheseOptics
    - PARTIALLY:
        - F-ThisCulling: Turn **OFF** `2. ... -> Skip out-of-range hidden shadow meshes`.
        - F-TheseFX: Disable `3. ... -> Skip inactive screen effects and finished shadow blends` and `2. ... -> Pause distant terrain shadow redraws when still`.
- **Other Optimization Mods**: if you see anything else mentioning `culling, shadow, physics, allocation, garbage-collection, etc`, they are _LIKELY_ not compatible. Every mod in this category will need a manual code audit to determine compatibility, the list will be updated.
- **Smoothie**: `ODT-EngineFixes` supersedes `Smoothie`. If `Smoothie` is detected in `BepInEx/plugins/`, EngineFixes logs an error, displays a warning notification, and aborts initialization with zero patches installed. Remove `Smoothie` before running EngineFixes.

## Technical Details & Benchmarks

See [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md) for the complete module-by-module breakdown, native x86-64 cave architecture, safety invariants, measured *Streets* & Main Menu telemetry benchmarks, and instructions for building and running the offline verification suite from source.

## License

MIT - see [LICENSE](LICENSE).
