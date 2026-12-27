# Rev EngineCore

**Author:** Revale  
**Version:** 0.7.4  
**Target:** Space Engineers 1 (1.211+) — Pulsar Client Plugin & Torch Dedicated Server Plugin

> [!WARNING]
> **First Draft / Early Public Release:** This is an initial public draft release. Expect rough edges, untested hardware or mod-list combinations, occasional bugs, and breaking config/API changes as the suite matures. Always back up your saves before testing, and please report issues with your `SpaceEngineers_*.log` and Pulsar `info.log`.

---

## Purpose

**Rev EngineCore** is a universal, zero-gameplay-dependency **engine performance & stability optimization plugin** for Space Engineers 1. It improves RAM usage, world load times, high-speed terrain stability, and multiplayer motion smoothness across vanilla and modded saves alike:

- **Planet Loader GC Coalescing (Route 3A):** Coalesces redundant full garbage collections during multi-planet loading to eliminate long load-time stalls.
- **Memory-Mapped Planet Cubemaps (Route 3B):** Replaces unmanaged `Marshal.AllocHGlobal` planet heightmap/biome buffers with OS-backed memory-mapped views, significantly lowering RAM footprint in multi-planet worlds.
- **Voxel Storage Compaction & RAM Profiler (Route 3C):** Compacts oversized voxel storage allocations on load and adds `/rc voxelram` and `/rc voxelcompact` (or `!rc ...` on Torch) diagnostics.
- **Voxel Physics Prefetch & Clipmap Lookahead (Route 5):** Prefetches voxel collision shapes along high-speed trajectories and extends client clipmap lookahead to reduce terrain pop-in and high-speed voxel phasing.
- **Multiplayer Cubic Hermite Sync & Server Priority (Route 6):** Smooths remote grid motion on clients via cubic Hermite interpolation and improves dedicated-server physics replication priority.
- **Shared `GridEnclosureService` (Route 7A):** Captures grid airtightness room snapshots once per rebuild and publishes them over a zero-coupling BCL `AppDomain` bus (`Rev.EngineCore.Enclosure.v1`), eliminating duplicate room scans across companion plugins. *(Active in singleplayer and hosted/dedicated-server worlds only, because Space Engineers instantiates `MyGridGasSystem` only on the host/server.)*

---

## Standalone or Paired?

**100% Standalone.** Works on any vanilla or modded Space Engineers world with zero required mods or companion plugins, and never alters gameplay balance, blocks, or recipes.

### Recommended Full-Suite Pairings
All 5 companion plugins in the suite benefit from running alongside **Rev EngineCore**:

| Companion Plugin | What Pairing Adds |
|---|---|
| **Rev Weather** *(highly recommended)* | Consumes `Rev EngineCore`'s shared `GridEnclosureService` (`Rev.EngineCore.Enclosure.v1`) so weather shelter scanning skips redundant room flood-fills in singleplayer and hosted worlds. |
| **Rev Acoustics** *(highly recommended)* | Consumes `Rev EngineCore`'s shared `GridEnclosureService` (`Rev.EngineCore.Enclosure.v1`) for instant, zero-scan cockpit/corridor/hangar reverb and bulkhead occlusion updates. |
| **Tidewright** | Benefits from lower multi-planet RAM pressure, smoother voxel terrain streaming near shorelines, and faster grid enclosure tracking on large ocean saves. |
| **Rev RenderBus** & **Rev RenderEngine** | Pair CPU/RAM/voxel optimizations with modernized DX11 rendering for smooth frame pacing end-to-end. |

---

## Architecture & Reviewer Guide (Pulsar PluginHub)

- **Source layout:**
  - `SharedCore/` — Pure, framework-neutral core data structures, wire codecs, and shared SE 1.211 patch specs (`SharedCore/Patches/`) compiled into both Pulsar and Torch builds (zero external bus DLL).
  - `ClientPlugin/src/` — Pulsar `IPlugin` entry point (`RevEngineCorePlugin.cs`), Harmony 2.4.2 transpilers (`Route3HarmonyTranspiler`, `Route6HarmonyTranspiler`), clipmap lookahead, and cubic Hermite client interpolation.
  - `TorchPlugin/src/` — Headless Torch `[PatchShim]` (`EngineCoreTorchPatchShim.cs`), `TorchPluginBase` entry (`RevEngineCoreTorchPlugin.cs`), and admin commands (`EngineCoreAdminCommands.cs`) using Torch's built-in PatchManager (zero `0Harmony` or client graphics references).
- **Safety & Privacy Guarantees:**
  - **Zero network / HTTP calls and zero `Process.Start`.**
  - **Zero obfuscation.**
  - **Isolated fault domains:** Each optimization route installs inside its own guarded block and fails cleanly back to vanilla SE behavior if a game update changes a target method signature (`EngineHookIlGuard.cs` verifies IL targets before patching).
  - **Local disk access (respects `-appdata` via `MyFileSystem.UserDataPath`):**
    - `<UserDataPath>\RevEngineCore\RevEngineCore.EngineHooks.xml` (or `<TorchDir>\RevEngineCoreTorch.EngineHooks.xml`) — optional config with per-route enable/disable toggles (`EnableRoute3AGc`, `EnableRoute3BMmap`, `EnablePhysicsPrefetch`, `EnableClipmapPatch`, `EnableMpInterpolation`, `EnableVoxelCompaction`), cache budget (`PlanetCacheMaxMB=1024`, `PlanetCacheMaxAgeDays=30`), and optional IL hash pins. Example: `<EngineHooks EnableClipmapPatch="false" PlanetCacheMaxMB="2048" />` (switches are attributes on `<EngineHooks>` root; per-attribute fallback on bad values).
    - `<UserDataPath>\RevEngineCore\PlanetCache\v1\` — persistent memory-mapped planet heightmap/material cache (`.rphm`/`.rpmm`, ~130 MB per 2048² planet, ~520 MB per 4096² planet). Leftover `.tmp.*` files are swept on startup, cache hits refresh timestamps, and automatic LRU eviction enforces `PlanetCacheMaxMB` (default 1024 MB) and `PlanetCacheMaxAgeDays` (default 30 days).
  - **Use of `unsafe` (`SharedCore/Patches/Route3MmapPlanetPatches.cs` only):** Required strictly to interface with Space Engineers' own unmanaged `MyHeightmapFace` native pointers when backing planet faces with memory-mapped views instead of `Marshal.AllocHGlobal`.
  - **Clean teardown:** Unsubscribes all session/chat events, shuts down memory-mapped views, clears `AppDomain` bus slots, and calls `_harmony.UnpatchAll(HarmonyId)` in `Dispose()`.

---

## Installation & Commands

### Pulsar (Client)
1. Install **Rev EngineCore** from PluginHub (when listed) or extract `RevEngineCore-Pulsar-v0.7.4.zip` into `%AppData%\Pulsar\Legacy\Local\RevEngineCore\`.
2. Enable **Rev EngineCore** in Pulsar and launch Space Engineers.
3. Chat diagnostics: `/rc voxelram [planets | detail <StorageName>]`, `/rc voxelcompact [status | on | off]`.

### Torch (Dedicated Server)
1. Drop `RevEngineCore-Torch-v0.7.4.zip` directly into Torch's `Plugins/` folder and restart Torch.
2. Admin commands: `!rcore status`, `!rcore route3`, `!rcore route5`, `!rcore route6`, `!rc voxelram`, `!rc voxelcompact`.

## Building From Source

```powershell
dotnet build ClientPlugin\RevEngineCore.csproj -c Release
dotnet build TorchPlugin\RevEngineCoreTorch.csproj -c Release
.\scripts\package-release.ps1
```
