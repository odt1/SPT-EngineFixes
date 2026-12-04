# SPT-EngineFixes

Clean-room, MIT-licensed client engine performance and bugfix plugin for SPT 4.1.6 (`EscapeFromTushonka.exe`).

**EngineFixes** focuses exclusively on verified and measured, lossless or tightly bounded Tushonka 𝓭𝓮𝓮𝓹 𝓯𝓻𝓲𝓮𝓭 engine, rendering, culling, shadow, physics, allocation, garbage-collection, and menu/UI optimizations. Zero graphics degradation, moar FPS (plus ~25% on my end), better CPU and GPU utilization, less bugs. Highly compatible with core community mods. Made with [science™](https://github.com/odt1/SPT-Telemetry), not vibes.

## Select highlights that were fixed, buckle up

- Brute-forcing ~200,000 shadow-casting objects every call in the game's `MainThread` to draw a table in an apartment 2 km away from you is *quite* a creative decision from a realism standpoint, but I'm just a casual, what do I know. You needed to scan only 149 btw.
- You thought that your bleeding-edge CPU with AVX2/SSE2 instructions would help you get more out of Tushonka? Well, *now* it will.
- Some *unnamed-game-company* didn't work around managing the BTR driver's intrusive thoughts about jumping over literally every fence in the whole digital world every frame. Now he is properly medicated. (And your own PMC also stopped firing 41 raycasts per frame into completely flat ground just to verify it isn't a vaultable fence.)
- The garbage collector was slamming the emergency brakes across your entire CPU every single time a piece of data moved millions of times a second, just to put a sticky note on it saying "check this later" - even when the sticky note was already there. Taught it how to read.
- The sun in Tushonka is a true tryhard - it forced the engine to re-paint 68,478 distant shadows onto a massive 4K canvas every minute on an infinite loop. While remaining stationary. Gave it a calendar and told it to take a nap.
- Every time a thread waited on a Unity job, it ran `strlen` + `BootConfig` lookup + `sscanf` + `double` division inside the job-wait spin loop on every single wait (~4–8% of the `MainThread`) looking for a `"job-system-wait-spin-time-ns"` value. The value was never there.
- Bots are very heavy to run in Tushonka!!1! True, especially when they bash their dumb invisible heads against world origin `(0, 0, 0)` every frame saturating the physics loop.
- Every single spent shell casing bouncing around in a scav shootout 180 meters away was still simulating full raycast bounce physics so it could authentically ricochet off a curb. Realism.
- Even 20 minutes deep into a raid, the hidden background videos were still silently decoding the entire time, just in case you missed the main-menu vibes. Pause was issued.
- Compiling Linux from scratch was stopped every time when opening a trader or clicking around your stash. There was an O(N²) lister, just saying. 
- Every single frame, your PMC was allocating fresh memory just to check whether an underbarrel grenade launcher had magically sprouted onto your rifle since the last frame. Spoiler: it hadn't.
- Unity was running heavy square-root math across 125,000 props on Streets to calculate exact camera distances - including marked invisible. Banned trigonometry for ghosts.
- The HUD acted as a bipolar interior designer: 80% of the time, it forced Unity to tear down the entire UI and re-measure every pixel on your screen-only to put every icon back in the exact same spot... 4-byte fix.
- Full-screen bleeding, death fade, heat distortion, and grayscale post-FX shaders happily kept running even when you were healthy, alive, and not standing in fire. Made them not.
- Thermal scopes flipped volumetric lighting off - except the volumetric renderer forgot to check the switch, ran the entire depth downsample and light pass anyway, and threw the result in the trash.
- Apparently, texture streaming in Tushonka was configured by flipping a coin on every single rifle part. AND thanks to a native Unity bug, if a scav 150 meters away happens to be holding the same optic as the one pressed literally against your eyeball, the engine overwrites your gun's distance with his - deciding "oh cool, this scope is a block and a half away, delete its textures first." *Tactical wireless texture theft.*
- On top of that, turning on `MipStreaming` left a Unity debug flag switched on that threw textures out of VRAM the second you turned your head, gave modern GPUs a 2016-era 1 GB budget, and blurred weapon icons and inspect previews every time an icon refreshed. *Next-gen photorealism.* Fixed the whole stack (including the Unity engine bug). In short - you can now actually **play with High textures ON** and not explode your PC. 
- Before drawing a frame, Unity checked whether every light in the map had moved - and then re-checked three more times in the exact same frame, just in case a bolted-down streetlamp decided to go for a walk in the last 0.002 milliseconds.
- And the best part? The moment you look through a scope, the game proudly ran that *exact same* 200,000-object shadow scan mentioned above *twice* per frame. For **extra** realism.

> Want the full list of fixes, x86-64 code caves, safety guarantees, benchmarks, and build instructions? Head over to [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md).

## Credits

Many ideas and research initially came from [**Smoothie**](https://sp-mod.com/mod/3132/smoothie) (HUGE thank you **morphox** for inspiration!) and cleanly re-implemented from binary/decomp ground truth from scratch (including fixing upstream issues) with *a ton* of custom measured new patches and fixes bolted on top.

## Installation

1. If you previously installed **Smoothie**, remove `BepInEx/plugins/Smoothie` (or move it out of `BepInEx/plugins/`).
2. Extract the release archive into your SPT 4.1.6 root folder so `BepInEx/plugins/ODT-EngineFixes/` contains both `ODT-EngineFixes.dll` and `EngineFixesNative.dll`.
3. Launch the game and enjoy free frames - everything safe and lossless is already on out of the box.

## Configuration (F12)

Drop it in and forget it, or press `F12` (BepInEx ConfigurationManager) to tweak things live without restarting:

- **Standard view** keeps it clean: one master switch per optimization category plus the handful of high-impact knobs you might actually care about (`Job worker threads`, opt-in `Cap raid physics simulation at 60 Hz`, opt-in `Keep GC paused during raids (high-RAM PCs)`, and `Disable all fixes (A/B test)` so you can toggle the entire mod off mid-raid and watch your FPS tank in real time).
- **Advanced view** (check *Advanced settings* in ConfigurationManager) unlocks all 63 individual fix toggles and tuning sliders if you like tinkering.

> **High-RAM tip (32 GB+)**: Enabling `Keep GC paused during raids` eliminates mid-firefight garbage collection stutters completely. It comes with an automatic heap-growth safety valve (default `4 GB`) and bounded `20 ms` incremental cleanup slices when you open your inventory, so your RAM never runs away.

## Compatibility

- **AI mods**: Built for full compatibility with `ORBIT` and `SAIN`. Apparently with no zooming bots issues.
- **Companion client mods**: Composes cleanly with community mods `ozen.Foldables`, `tarkin.doordash` (automatic `HitCollider` trigger yield), `EuroDollarsrublesconverter`, `CaliberUnderName` (those were the only ones that needed specific workarounds on my 100+ client modlist). Also yields vaulting automatically if `BetterClimbing` is installed, and pairs with `SPT-Dynamic-External-Resolution` (DERP) for scope-in / PiP rendering.
- **Smoothie**: `ODT-EngineFixes` supersedes `Smoothie`. If `Smoothie` is detected in `BepInEx/plugins/`, EngineFixes logs an error, displays a warning notification, and aborts initialization with zero patches installed. Remove `Smoothie` before running EngineFixes.

## Technical Details & Benchmarks

See [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md) for the complete module-by-module breakdown, native x86-64 cave architecture, safety invariants, measured *Streets* & Main Menu telemetry benchmarks, and instructions for building and running the offline verification suite from source.

## License

MIT - see [LICENSE](LICENSE).
