# ODT-EngineFixes

Clean-room, MIT-licensed client engine performance and bugfix plugin for SPT 4.1.6 (`EscapeFromTushonka.exe`).

EngineFixes focuses exclusively on verified, lossless or tightly bounded engine, rendering, culling, shadow, physics, allocation, garbage-collection, and menu/UI optimizations — with zero bot AI throttling, zero animator pausing, zero depth-occlusion wallhacks, and zero custom HTTP backend replacements.

## Highlights

- **Native runtime patches (`UnityPlayer.dll` + `mono-2.0-bdwgc.dll`)**: In-memory PE RSDS build-ID verified, GAS-assembled x86-64 AVX2/SSE2 optimizations applied and restored stop-the-world via `EngineFixesNative.dll` (`GC_dirty_inner`, `mono_gc_wbarrier_set_field`, cooperative-GC safe-region stubs, renderer visibility scan, `NotifyInvisible`, lockless `IsStateMachineBehaviour`, zero-agent NavMesh obstacle skips, O(1) light count, LOD loop v2, shader property lookups and STLF-free packing, light culling loops, UI `RectTransform`/`Canvas` pass, and cached QPC `ujob_wait_for` spin budget plus optional `JobWorkerCount`).
- **Culling, lighting, and shadow optimizations**: Spatial static `LODGroup` frustum/distance/scope culler with disabled-renderer mesh bounds and swap-remove safety, double-buffered dirty-slot `CullingManager` + dense `CullingJob`, `BaseLightSystem` and `LampSystem` steady-state optimization without Mono `gshared` generic patches, static `ShadowsOnly` proxy culling, and `DistantShadow` idle gating.
- **Rendering and raid fixes**: Hidden menu video pausing, off-camera `AmbientLight` buffer skipping, completed `DistantShadow` blend suppression, idle fullscreen screen-effect skipping, material-sorted opaque geometry, non-local muzzle shadow removal, hardened cloud `CommandBufferManager` caching, and fixes for the base game's bot-renderer dictionary, `SpawnDelaysService`, and landed airdrop rigidbody leaks.
- **Physics and movement**: Scene-load `16x16` multi-box pruning broadphase regions, auto-guarded `HitCollider` trigger matrix pruning (yields automatically if any external mod registers a physics trigger listener), the base game's 4 auto-vaulting raycast fixes (yields automatically to `BetterClimbing`), combat physics trims (`ColliderExtrusion`, distant `Shell` casings, `LaserBeam`, distant out-of-view BTR surface snaps), and an opt-in steady 60 Hz raid physics accumulator.
- **Memory, GC, and menu/UI responsiveness**: Opt-in raid GC pausing with configurable heap-growth safety valve and bounded 20 ms inventory incremental GC slices, Mono TLS buffer reuse, empty Unity `OnGUI` layout reuse, per-frame allocation trims, zero-alloc `MongoID` parsing, pooled `Newtonsoft.Json` item deserialization, O(1) wishlist and UI/inventory bindable event hubs, cached handbook lookups, `FilterPanel`/`HandbookFilterPanel` indexing, `TradingItemView` rebuild trimming, and zero-alloc `CompoundItem.CalculateExtraSize` traversal.

## Compatibility

- **AI mods**: Built for full compatibility with `ORBIT`, `SAIN`, `SPT-BigBrain`, and `SPT-Waypoints` (never touches bot `Animator`s, IK, `VisualPass`, `MovementContext` AI movement, bot weapons, or bot spawn throttling).
- **Companion client mods**: Composes cleanly with `SPT-Dynamic-External-Resolution` (DERP), `BetterClimbing` (automatic vaulting yield), `ozen.Foldables`, `tarkin.doordash` (automatic `HitCollider` trigger yield), `EuroDollarsrublesconverter`, `CaliberUnderName`, and `ODT-Telemetry` (native caves are exposed for automatic ETW symbolization).
- **Smoothie**: `ODT-EngineFixes` supersedes `Smoothie`. If `Smoothie` is detected in `BepInEx/plugins/`, EngineFixes logs an error, displays a warning notification, and aborts initialization with zero patches installed. Remove `Smoothie` before running EngineFixes.

## Configuration (F12)

Press `F12` (BepInEx ConfigurationManager) to configure EngineFixes. Standard mode shows clean master switches for each of the 6 optimization groups plus high-impact options (`Job worker threads`, `Cap raid physics simulation at 60 Hz`, `Keep GC paused during raids`, and `Disable all fixes (A/B test)`). Enable **Advanced settings** in ConfigurationManager to toggle individual sub-fixes and tuning thresholds.

## Installation

1. Remove `BepInEx/plugins/Smoothie` if installed.
2. Extract the release archive into your SPT 4.1.6 root folder so `BepInEx/plugins/ODT-EngineFixes/` contains both `ODT-EngineFixes.dll` and `EngineFixesNative.dll`.

## Building from Source

```powershell
# 1. Build EngineFixesNative.dll (MSYS2 UCRT64 via Git Bash)
bash Native/build.sh

# 2. Verify all 17 x86-64 GAS code caves against EscapeFromTushonka.exe runtime binaries
bash tools/asm/verify_all.sh

# 3. Build plugin & run automated offline verification suite
dotnet build Client/EngineFixes.Client.csproj -c Release -p:SptPath="C:\Games\SPT"
dotnet run --project Tests/EngineFixes.Tests/EngineFixes.Tests.csproj -c Release
```

## License

MIT — see [LICENSE](LICENSE).
