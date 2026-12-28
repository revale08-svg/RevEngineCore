# Changelog — Rev EngineCore

- **Type:** Standalone combined Pulsar Client Plugin + Torch Server Plugin (`net48`, x64, Harmony 2.4.2 / Harmony 3 on Pulsar Legacy `CLR` & Interim `CoreCLR` `.NET 10` / `[PatchShim]` on Torch server)
- **Target:** Space Engineers 1.211 (Warfare 3)
- **Current Version:** `v0.7.4`
- **Slot / Bus Contract:** `Rev.EngineCore.Enclosure.v1` (Route 7A grid-enclosure snapshots via `GridEnclosureWire`); all other routes are self-contained with no external bus dependency.

---

## Complete Feature Inventory (as of v0.7.4)

### Route 3A — Planet-Loader GC Coalescer
- Rewrites `IVRageSystem.CollectGC` calls inside `MyPlanetTextureMapProvider.GetMaps`, `GetHeightmap`, and `GetDetailMap` via MSIL transpiler. Suppresses managed GCs during planet load (up to 12 suppressions / 512 MB watermark / 1.5 s cooldown), flushing once after `SessionReady`. Telemetry via `Route3TelemetryBus`; falls through to vanilla on any fault.

### Route 3B — OS-Level `MapViewOfFile` Demand-Paged Planet Cubemaps (`Route3MmapPlanetPatches`, 5 patch targets)
- Eliminates multi-GB committed planet heightmap & material-map RAM on multi-planet saves by pre-baking 64-byte-aligned `2050`-stride (R+2) `.rphm`/`.rpmm` SSD cache files and mapping them read-only via Windows `MapViewOfFile` (`FileShare.Read | FileShare.Delete`). The OS demand-pages distant planet cubemaps out of working set with zero pagefile pressure and zero texture/terrain quality loss.
- Warm boot uses stream-only header parsing (zero `File.ReadAllBytes` spike) and fingerprints both loose face files and packed `_legacy.bin` / `.sbm` mod archives.
- Preserves `PruningTree == null` for `1024²`/`4096²` modded planets, guards `MyCubemapData<byte>.Dispose` against null `m_data`, cleans partial-bake lease refs on exception, and fixes Keen's `MyPlanetStorageProvider.Close` unmanaged `ushort*` UAF by closing `Shape` before `ReleaseHeightMap`.
- 5 patch targets: `MyPlanetStorageProvider.Close`, `MyPlanetTextureMapProvider.GetHeightMap` (prefix + postfix), `GetMaps` (prefix), `MyHeightmapFace.Dispose` (postfix), `MyCubemapData<byte>.Dispose` (prefix).
- `AllowUnsafeBlocks` is required; `unsafe` is scoped to the 12 methods that directly manipulate pointer types (`TryLoadHeightWarm`, `TryBakeAndSwapHeight`, `TryLoadMapsWarm`, `TryBakeAndSwapMaps`, `CreateHeightFace`, `CreateByteFace`, `SwapHeightPointer`, `SwapBytePointer`, `CopyU16`, `CopyU8`, `TryPin`, `CubemapDataDisposePrefix`).

### Route 3C — Voxel Compaction & RAM Profiler
- Phase 1A: `/rc voxelram [planets | detail <Name>]` read-only octree RAM profiler (macro nodes, micro-nodes, entry/bucket bytes, ideal-prime waste, cached chunks, serialized bytes, compaction counters). No sim polling.
- Phase 1B: `/rc voxelcompact [status|on|off]` toggles load-time micro-octree compaction for subsequent storage loads; not persisted.
- Phases 1C/1D (cold-leaf paging) are **HOLD / disabled** by owner lock and are not included in this release.
- Optional config: `<UserDataPath>\RevEngineCore\RevEngineCore.EngineHooks.xml` / `RevEngineCoreTorch.EngineHooks.xml` with per-route switches, cache limits (`PlanetCacheMaxMB`, `PlanetCacheMaxAgeDays`), and optional IL hash pinning.

### Route 5 — Velocity-Adaptive Voxel Prefetch + Clipmap Lookahead
- **5A physics (4 patches)** on `MyVoxelPhysicsBody` (`UpdateAfterSimulation10` callers `MyVoxelMap` + `MyVoxelPhysics`, `CreateShape`, `CreateVoxelMap`): swept shape prediction at ≥ 80 m/s (1.0 s horizon, 240 m / 1200 cells max span, 8 m hull padding). Open-sky clearance test skips provably clear prefetch. Uses an 8-deep `[ThreadStatic]` save/restore stack for nested voxel update unwinding.
- **5A clipmap lookahead** (`Route5ClipmapLookaheadPatch`, client only): `MyVoxelClipmap.Update` prefix + postfix + finalizer. Lead ≥ 25 m/s, 0.35 s lead, max 96 m, teleport guard 250 m.

### Route 6A — Server Physics Replication Priority
- MSIL transpiler on `MyReplicationServer.ScheduleStateGroupSync`: boosts closing/fast grids (interval → 1 tick within 1 km at ≥ 50 m/s closing), throttles distant calm grids (doubles interval, cap 60 nominal ticks). Bypasses: controlled/RC grids, parented/docked groups, static/closed grids. Fault-latching with `!rcore route6` (Torch) or telemetry (Pulsar).

### Route 6B — Client Cubic Hermite Sync + Adaptive Playout (Pulsar only)
- Cubic Hermite interpolation on `MyAnimatedSnapshotSync.Update` with pivot-drift, speed, discontinuity, and overshoot guards. Adaptive playout estimator (base 64 ms, range 48–160 ms, `+2.5×jitter`), BitStream-free, normalized for sub-1.0 server sim speed, monotonically non-decreasing against `clientTimestamp`.

### Route 7A — Unified `GridEnclosureService` (3 patches, ch `49217`, bus key `Rev.EngineCore.Enclosure.v1`)
- Patches `MyGridGasSystem.OnBackgroundTaskFinished`, `OnGridClosing`, `Clear`; publishes immutable BCL-only `object[4]` snapshots into `GridEnclosureBus` for cross-plugin sharing across `Assembly.Load(byte[])` identity boundaries. Active in singleplayer and host/server sessions only (`MyGridGasSystem` exists only on the server).

### Safety & Degradation Guards
- Every Harmony/PatchShim target resolved by exact signature. Misses → `[WARN]` and feature stays inactive (never partially active).
- All channel hook/unhook paths are exception-safe and lock-guarded.
- Logging uses `MyLog.Default` with `[RevaleCorePulsar]` / NLog with `[RevaleCoreTorch]` prefix.

---

## Version History

All notable changes for the standalone **Rev EngineCore** publish package.

## [Unreleased] — 2026-12-28

### Changed
- **Pulsar v2.5.0 Interim (`.NET 10` / `CoreCLR`) support (`PluginHub/RevEngineCore.xml`):** Updated `<Runtimes>` from `CLR` to `CLR;CoreCLR` so PluginHub lists Rev EngineCore on both Pulsar Legacy (`.NET Framework 4.8`) and Pulsar Interim (`.NET 10`).

### Fixed
- **Pulsar v2.5.0 Harmony V3 (`3.0.0-rc.11`) `net48` `modreq(InAttribute)` crash (`SharedCore/Patches/Route5VoxelPrefetchPatches.cs`):** Retargeted `MyVoxelPhysicsBody.UpdateAfterSimulation10` (which calls `get_WorldMatrixInvScaled()` with `modreq(InAttribute)`) to its two zero-`modreq` callers `MyVoxelMap.UpdateAfterSimulation10` and `Sandbox.Game.Entities.MyVoxelPhysics.UpdateAfterSimulation10` (`ExpectedPatchCount = 4`), backed by a zero-alloc 8-deep `[ThreadStatic]` save/restore stack for nested voxel updates (compatible with both Pulsar Harmony and Torch `PatchManager`). Verified Client + Torch Release `0w/0e` and live on Pulsar v2.5.0 Legacy + Interim `.NET 10` (`Route5Physics=4/4`, `0` errors).

## [0.7.5] - 2026-12-27

### Fixed
- Medium blocker in `SharedCore/Route3MmapCore.cs`: session-active cache file tracking (`ConcurrentDictionary<string,byte>` OrdinalIgnoreCase, marked on write/open/map in `TryAtomicWriteStream`, `TryOpenRead`); startup sweep limited to `*.tmp.*` + age only (no size eviction via 0L); size eviction + active-size-exceed hint (once-per-session via Volatile flag) moved to new `PruneOnSessionUnload` / `ClearSessionActiveFiles` / `MarkSessionActive` wired into client `OnSessionUnloading`/`OnSessionLoading` and Torch `OnSessionStateChanged`.
- Low: `EngineHookIlGuard.cs` config now falls back per-attribute/value with warn (supports "off", does not disable unrelated switches on one bad attr).
- Low: Short exact `<EngineHooks ...="..."/>` example added to README.md; ASCII `-` cleaned in `PluginHub/RevEngineCore.xml`; `package-release.ps1` line 17 fixed to copy from PluginHub/.
- CHANGELOG entry.

## [0.7.4] — 2026-12-24

### Added
- Per-route configuration switches in `RevEngineCore.EngineHooks.xml` (`EnableRoute3AGc`, `EnableRoute3BMmap`, `EnablePhysicsPrefetch`, `EnableClipmapPatch`, `EnableMpInterpolation`, `EnableVoxelCompaction`) plus bounded planet cache limits (`PlanetCacheMaxMB=1024`, `PlanetCacheMaxAgeDays=30`).
- Startup `*.tmp.*` sweep and automatic LRU size/age eviction for `PlanetCache\v1`, with `LastWriteTimeUtc` touch on cache hits and safe skip for in-use mapped files.

### Changed
- Removed the dormant Route 7B Atlas Worker (`Route7BAtlasWorkerService.cs`, `Route7BAtlasCore.cs`, channel `49218`) from the public `RevEngineCore` release (belongs exclusively to the unreleased Discoverse companion mod).
- Documented host/singleplayer-only scope for `GridEnclosureService`, exact planet cache location & disk footprint, and cleaned PluginHub manifest (`<Runtimes>CLR</Runtimes>`, `<Platforms>Windows;Proton</Platforms>`, removed redundant `Lib.Harmony` NuGet reference and duplicate root manifest).

### Fixed
- **Respect `-appdata` (`MyFileSystem.UserDataPath`):** Moved both `RevEngineCore.EngineHooks.xml` and `PlanetCache\v1` out of hardcoded `%AppData%`/`%LocalAppData%` into `<UserDataPath>\RevEngineCore\`.
- **8192² planet pruning-tree rewrite loop (`Route3MmapCore.cs`):** Raised shared `Route3MmapFormat.MaxPruningBytes` from `32 MB` to `128 MB` and enforced the exact same check in the writer before writing, so 8192² planets (`53.7 MB` pruning trees) cache cleanly on first load.
- Fixed `CHANGELOG.md` config filename (`RevaleCorePulsar.EngineHooks.xml` → `RevEngineCore.EngineHooks.xml`).

## [0.7.3] — 2026-12-20

### Changed
- **Compliance Batch 1+2:** Narrowed `Route3MmapPlanetPatches.cs` class-level `unsafe` to 12 pointer-using methods only (`TryLoadHeightWarm`, `TryBakeAndSwapHeight`, `TryLoadMapsWarm`, `TryBakeAndSwapMaps`, `CreateHeightFace`, `CreateByteFace`, `SwapHeightPointer`, `SwapBytePointer`, `CopyU16`, `CopyU8`, `TryPin`, `CubemapDataDisposePrefix`). Zero runtime behavior change; `AllowUnsafeBlocks` remains required.
- Added `<Author>Revale</Author>` to `TorchPlugin/manifest.xml`.
- Aligned dev `RevaleCoreTorch.csproj` and `manifest.xml` to `v0.7.3` (were `v0.7.2`).

### Note — Underlying engine routes
The engine routes bundled in this release (`3A`, `3B`, `3C Phase 1A/1B`, `5`, `6A/6B`, `7A`, `7B`) are battle-tested across dev builds `v0.5.0`–`v0.7.3` with live SE `1.211` multi-planet Providence verification (3.0× faster planet load), `DiscoverseBusTests 439/439 PASS`, and dual cross-model reviews. Route 3C Phases 1C/1D (cold-leaf paging) remain **HOLD** per owner lock.

### Verification
- All 4 csproj projects built `Release --no-incremental TreatWarningsAsErrors=true`: `0 Warning(s), 0 Error(s)`.
- `RevaleCoreTests`: 100% PASS.
- Dev and publish `Route3MmapPlanetPatches.cs` are in parity (12 identical method-level `unsafe` annotations).
