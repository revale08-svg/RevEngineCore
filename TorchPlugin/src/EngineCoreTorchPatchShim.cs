using System;
using System.Collections.Generic;
using System.IO;
using NLog;
using Revale.Core.Layer2;
using Revale.Core.Torch;
using Torch.Managers.PatchManager;
using VRage.FileSystem;

namespace Rev.EngineCore.Torch
{
    /// <summary>
    /// Headless Torch [PatchShim] wiring universal SE 1.211 engine optimization patches
    /// (Route 7A GridEnclosure, Route 5 VoxelPrefetch, Route 3A PlanetLoader GC coalescing,
    /// Route 3B Mmap planet cubemaps, Route 3C VoxelCompaction, and Route 6A ServerPriority)
    /// through Torch's built-in PatchManager with ZERO 0Harmony or client graphics references.
    /// </summary>
    [PatchShim]
    public static class EngineCoreTorchPatchShim
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        public static bool IsEnclosurePatched { get; private set; }

        public static int AppliedEnclosurePatchCount { get; private set; }

        public static bool IsRoute5Patched { get; private set; }

        public static int AppliedRoute5PatchCount { get; private set; }

        public static bool IsRoute3MmapPatched { get; private set; }

        public static int AppliedRoute3MmapPatchCount { get; private set; }

        public static int RegisteredRoute3Sites { get; private set; }

        public static bool IsRoute3Patched
        {
            get { return Route3TelemetryBus.IsPatchActive; }
        }

        public static int RegisteredRoute6Sites { get; private set; }

        public static bool IsRoute6Patched
        {
            get { return Route6TelemetryBus.IsServerPatchActive; }
        }

        public static void Patch(PatchContext ctx)
        {
            IsRoute3MmapPatched = false;
            AppliedRoute3MmapPatchCount = 0;
            Route3MmapPlanetPatches.Shutdown();
            Route3VoxelCompactionPatches.SetRegistered(false);

            if (ctx == null)
            {
                IsEnclosurePatched = false;
                AppliedEnclosurePatchCount = 0;
                IsRoute5Patched = false;
                AppliedRoute5PatchCount = 0;
                RegisteredRoute3Sites = 0;
                AppliedRoute3MmapPatchCount = 0;
                IsRoute3MmapPatched = false;
                RegisteredRoute6Sites = 0;
                GridEnclosurePatches.SetActive(false);
                Route5VoxelPrefetchPatches.SetActive(false);
                Route3PlanetLoaderPatches.ResetPatchState();
                Route6ServerPriorityPatches.ResetPatchState();
                Log.Warn("RevEngineCoreTorch: PatchContext was null; engine patches skipped.");
                return;
            }

            Action<string> warn = msg => Log.Warn("RevEngineCoreTorch: " + msg);
            Action<string> info = msg => Log.Info("RevEngineCoreTorch: " + msg);
            string cfgPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RevEngineCoreTorch.EngineHooks.xml");
            var hookConfig = EngineHookConfig.Load(cfgPath, warn);
            string userDataRoot = null;
            try { if (!string.IsNullOrEmpty(MyFileSystem.UserDataPath)) userDataRoot = MyFileSystem.UserDataPath; } catch { }
            if (string.IsNullOrEmpty(userDataRoot)) userDataRoot = AppDomain.CurrentDomain.BaseDirectory;
            string cacheRoot = Path.Combine(userDataRoot, "RevEngineCore", "PlanetCache", "v1");
            Rev.EngineCore.Route3MmapCache.Configure(cacheRoot, hookConfig.PlanetCacheMaxMB, hookConfig.PlanetCacheMaxAgeDays);

            int appliedEnclosure = ApplySpecs(ctx, GridEnclosurePatches.GetPatchTargetSpecs(warn));
            AppliedEnclosurePatchCount = appliedEnclosure;
            IsEnclosurePatched = appliedEnclosure == GridEnclosurePatches.ExpectedPatchCount;
            GridEnclosurePatches.SetActive(IsEnclosurePatched);

            int appliedRoute5 = ApplySpecs(ctx, Route5VoxelPrefetchPatches.GetPatchTargetSpecs(warn));
            AppliedRoute5PatchCount = appliedRoute5;
            IsRoute5Patched = appliedRoute5 == Route5VoxelPrefetchPatches.ExpectedPatchCount;
            Route5VoxelPrefetchPatches.SetActive(IsRoute5Patched);

            int registeredRoute3 = 0;
            try
            {
                registeredRoute3 = Route3TorchTranspiler.Register(ctx, warn);
            }
            catch (Exception ex)
            {
                registeredRoute3 = 0;
                Route3PlanetLoaderPatches.ResetPatchState();
                Log.Error(ex, "RevEngineCoreTorch: Route 3 PatchShim registration failed (isolated; other routes remain active).");
            }

            RegisteredRoute3Sites = registeredRoute3;

            try
            {
                AppliedRoute3MmapPatchCount = ApplySpecs(ctx, Route3MmapPlanetPatches.GetPatchTargetSpecs(hookConfig, info, warn));
                IsRoute3MmapPatched = AppliedRoute3MmapPatchCount == Route3MmapPlanetPatches.ExpectedPatchCount;
                Route3MmapPlanetPatches.SetActive(IsRoute3MmapPatched);
            }
            catch (Exception ex)
            {
                AppliedRoute3MmapPatchCount = 0;
                IsRoute3MmapPatched = false;
                Route3MmapPlanetPatches.Shutdown();
                Log.Error(ex, "RevEngineCoreTorch: Route 3B mmap PatchShim registration failed (isolated; other routes remain active).");
            }

            try
            {
                Route3VoxelCompactionPatches.SetRegistered(ApplySpecs(ctx,
                    Route3VoxelCompactionPatches.GetPatchTargetSpecs(hookConfig, info, warn)) == 1);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevEngineCoreTorch: Route 3C compaction registration failed (isolated).");
            }
            info(Route3VoxelCompactionPatches.Status);

            int registeredRoute6 = 0;
            try
            {
                registeredRoute6 = Route6TorchTranspiler.Register(ctx, warn);
            }
            catch (Exception ex)
            {
                registeredRoute6 = 0;
                Route6ServerPriorityPatches.ResetPatchState();
                Log.Error(ex, "RevEngineCoreTorch: Route 6 PatchShim registration failed (isolated; other routes remain active).");
            }

            RegisteredRoute6Sites = registeredRoute6;

            Log.Info(
                "RevEngineCoreTorch: PatchShim registered Route7A={0}/{1} (active={2}), Route5={3}/{4} (active={5}), Route3Registrations={6}/{7}, Route3Mmap={8}/{9} (active={10}), Route6Registrations={11}/1.",
                appliedEnclosure,
                GridEnclosurePatches.ExpectedPatchCount,
                IsEnclosurePatched,
                appliedRoute5,
                Route5VoxelPrefetchPatches.ExpectedPatchCount,
                IsRoute5Patched,
                registeredRoute3,
                Route3PlanetLoaderPatches.ExpectedSiteCount,
                AppliedRoute3MmapPatchCount,
                Route3MmapPlanetPatches.ExpectedPatchCount,
                IsRoute3MmapPatched,
                registeredRoute6);
        }

        private static int ApplySpecs(PatchContext ctx, List<PatchTargetSpec> specs)
        {
            int applied = 0;
            for (int i = 0; i < specs.Count; i++)
            {
                PatchTargetSpec spec = specs[i];
                if (spec.Target == null)
                {
                    continue;
                }

                try
                {
                    MethodRewritePattern pattern = ctx.GetPattern(spec.Target);
                    if (spec.Prefix != null)
                    {
                        pattern.Prefixes.Add(spec.Prefix);
                    }

                    if (spec.Postfix != null)
                    {
                        pattern.Suffixes.Add(spec.Postfix);
                    }

                    applied++;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "RevEngineCoreTorch: failed registering Torch PatchShim '{0}'.", spec.Name);
                }
            }

            return applied;
        }
    }
}
