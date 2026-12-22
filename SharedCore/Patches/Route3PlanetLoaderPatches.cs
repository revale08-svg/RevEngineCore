using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Rev.EngineCore;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.GameSystems;
using VRage;
using VRage.Game;
using VRage.Library;

namespace Revale.Core.Layer2
{
    public static class Route3PlanetLoaderPatches
    {
        public const int ExpectedSiteCount = 3;

        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance
            | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding;
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static readonly Type ProviderType = typeof(MyPlanetTextureMapProvider);
        internal static readonly MethodInfo CollectGcMethod = typeof(IVRageSystem).GetMethod(nameof(IVRageSystem.CollectGC),
            PublicInstance, null, new[] { typeof(int), typeof(GCCollectionMode) }, null);
        private static readonly MethodInfo[] Targets =
        {
            ProviderType.GetMethod(nameof(MyPlanetTextureMapProvider.GetMaps), PublicInstance, null, new[] { typeof(MyPlanetMapTypeSet) }, null),
            ProviderType.GetMethod(nameof(MyPlanetTextureMapProvider.GetHeightmap), PublicInstance, null, Type.EmptyTypes, null),
            ProviderType.GetMethod(nameof(MyPlanetTextureMapProvider.GetDetailMap), PublicInstance, null, new[] { typeof(string) }, null)
        };
        private static readonly MethodInfo[] Replacements =
        {
            GetInterceptor(nameof(InterceptGetMapsCollectGC)),
            GetInterceptor(nameof(InterceptGetHeightmapCollectGC)),
            GetInterceptor(nameof(InterceptGetDetailMapCollectGC))
        };

        private static readonly FieldInfo HeightMaps = typeof(MyHeightMapLoadingSystem).GetField("m_heightMaps", PrivateInstance);
        private static readonly FieldInfo PlanetMaps = typeof(MyHeightMapLoadingSystem).GetField("m_planetMaps", PrivateInstance);
        private static readonly FieldInfo DitherTilesets = typeof(MyHeightMapLoadingSystem).GetField("m_ditherTilesets", PrivateInstance);
        private static readonly FieldInfo TileBuffer = typeof(MyTileTexture<byte>).GetField("m_nativeBuffer", PrivateInstance);

        private static readonly Route3GcPolicyConfig Config = Route3GcPolicyConfig.Default;
        private static readonly object PatchLock = new object();
        private static int _patchedSites;

        private static readonly object LoadLock = new object();
        private static bool _loading;
        private static long _baselineManagedBytes;
        private static int _suppressedSinceCollect;
        private static long _lastCollectStopwatchTicks;

        internal static MethodInfo GetTarget(PlanetLoaderSite site) => Targets[(int)site];
        internal static MethodInfo GetReplacement(PlanetLoaderSite site) => Replacements[(int)site];

        private static MethodInfo GetInterceptor(string name) => typeof(Route3PlanetLoaderPatches).GetMethod(name,
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding, null,
            new[] { typeof(IVRageSystem), typeof(int), typeof(GCCollectionMode) }, null);

        internal static void ResetPatchState()
        {
            lock (PatchLock)
            {
                _patchedSites = 0;
                Route3TelemetryBus.SetPatchActive(false, 0);
            }
        }

        internal static void ReportPatchedSite(PlanetLoaderSite site, bool matched)
        {
            lock (PatchLock)
            {
                int bit = 1 << (int)site;
                _patchedSites = matched ? _patchedSites | bit : _patchedSites & ~bit;
                int patchedCount = (_patchedSites & 1) + ((_patchedSites >> 1) & 1) + ((_patchedSites >> 2) & 1);
                Route3TelemetryBus.SetPatchActive(patchedCount == ExpectedSiteCount, patchedCount);
            }
        }

        internal static void Warn(Action<string> logWarn, string message)
        {
            try { logWarn?.Invoke(message); }
            catch (Exception) { /* Logging must not prevent vanilla fallback. */ }
        }

        public static void InterceptGetMapsCollectGC(IVRageSystem system, int generation, GCCollectionMode mode)
            => Intercept(PlanetLoaderSite.GetMaps, system, generation, mode);

        public static void InterceptGetHeightmapCollectGC(IVRageSystem system, int generation, GCCollectionMode mode)
            => Intercept(PlanetLoaderSite.GetHeightmap, system, generation, mode);

        public static void InterceptGetDetailMapCollectGC(IVRageSystem system, int generation, GCCollectionMode mode)
            => Intercept(PlanetLoaderSite.GetDetailMap, system, generation, mode);

        private static void Intercept(PlanetLoaderSite site, IVRageSystem system, int generation, GCCollectionMode mode)
        {
            lock (LoadLock)
            {
                try
                {
                    Route3TelemetryBus.RecordRequest(site);
                    long managed = GC.GetTotalMemory(false);
                    Route3TelemetryBus.ObserveManagedBytes(managed);
                    if (system != null && _loading && Route3TelemetryBus.IsPatchActive && Route3TelemetryBus.IsOptimizationEnabled)
                    {
                        double elapsed = (Stopwatch.GetTimestamp() - _lastCollectStopwatchTicks) / (double)Stopwatch.Frequency;
                        var decision = Route3PlanetLoaderPolicy.Evaluate(true, managed, _baselineManagedBytes,
                            _suppressedSinceCollect, elapsed, Config);
                        if (decision == Route3GcDecision.Suppress)
                        {
                            Route3TelemetryBus.RecordSuppressed();
                            _suppressedSinceCollect++;
                            return;
                        }
                    }
                }
                catch (Exception)
                {
                    // A failed policy/sample must not prevent the original call.
                }

                // Preserve vanilla callvirt semantics (including a null receiver or engine exception).
                // A failing engine call must not be retried or miscounted as a successful collection.
                system.CollectGC(generation, mode);
                RebaseAfterCollection(false);
            }
        }

        private static void RebaseAfterCollection(bool final)
        {
            _suppressedSinceCollect = 0;
            try
            {
                if (final)
                    Route3TelemetryBus.RecordFinalFlush();
                else
                    Route3TelemetryBus.RecordExecuted();

                if (_loading)
                {
                    _lastCollectStopwatchTicks = Stopwatch.GetTimestamp();
                    _baselineManagedBytes = GC.GetTotalMemory(false);
                }
            }
            catch (Exception)
            {
                _loading = false; // Without a reliable baseline, leave subsequent calls vanilla.
            }
        }

        public static void BeginSessionLoad()
        {
            lock (LoadLock)
            {
                ClearLoadState();
                try
                {
                    Route3TelemetryBus.ResetCounters();
                    _baselineManagedBytes = GC.GetTotalMemory(false);
                    Route3TelemetryBus.ObserveManagedBytes(_baselineManagedBytes);
                    _lastCollectStopwatchTicks = Stopwatch.GetTimestamp();
                    _loading = true;
                }
                catch (Exception) { /* Leave collection in passthrough mode. */ }
            }
        }

        public static void FlushDeferredLoadGcIfNeeded()
        {
            lock (LoadLock)
            {
                try
                {
                    _loading = false;
                    if (_suppressedSinceCollect > 0 && Config.RunFinalCollectOnSessionReady && Route3TelemetryBus.IsOptimizationEnabled)
                    {
                        IVRageSystem system = MyVRage.Platform?.System;
                        if (system == null)
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Default);
                        else
                            system.CollectGC(GC.MaxGeneration, GCCollectionMode.Default);
                        RebaseAfterCollection(true);
                    }
                }
                catch (Exception) { /* A best-effort final collection must not abort session readiness. */ }
                finally
                {
                    ClearLoadState();
                    SampleMemory();
                }
            }
        }

        public static void ResetSessionState()
        {
            lock (LoadLock)
                ClearLoadState();
        }

        private static void ClearLoadState()
        {
            _loading = false;
            _suppressedSinceCollect = 0;
            _baselineManagedBytes = 0;
            _lastCollectStopwatchTicks = 0;
        }

        public static string FormatTelemetrySummary() => Route3TelemetryBus.FormatSummary();

        public static void SampleHeightMapLoadingSystemMemory()
        {
            lock (LoadLock)
                SampleMemory();
        }

        private static void SampleMemory()
        {
            try
            {
                Route3TelemetryBus.ObserveManagedBytes(GC.GetTotalMemory(false));
                int gen2Count = GC.CollectionCount(2);
                var cache = MyHeightMapLoadingSystem.Static;
                if (cache == null)
                {
                    Route3TelemetryBus.PublishMemorySample(0, 0, 0, 0, gen2Count);
                    return;
                }

                var heights = HeightMaps?.GetValue(cache) as ConcurrentDictionary<string, MyHeightCubemap>;
                var materials = PlanetMaps?.GetValue(cache) as ConcurrentDictionary<string, MyCubemap[]>;
                var tiles = DitherTilesets?.GetValue(cache) as ConcurrentDictionary<string, MyTileTexture<byte>>;
                if (heights == null || materials == null || tiles == null || TileBuffer == null)
                    return;

                // Enumerate without locking the engine's cache or retaining any engine object after this sample.
                var seen = new HashSet<object>(ReferenceComparer.Instance);
                long residentHeights = 0, residentMaterials = 0, residentTiles = 0, bytes = 0;
                foreach (var entry in heights)
                {
                    if (entry.Value == null || !seen.Add(entry.Value))
                        continue;
                    residentHeights++;
                    var faces = entry.Value.Faces;
                    if (faces == null)
                        continue;
                    foreach (var face in faces)
                    {
                        if (face != null && seen.Add(face))
                            AddBytes(ref bytes, Route3PlanetLoaderPolicy.EstimateHeightCubemapNativeBytes(face.Resolution, 1));
                    }
                }

                foreach (var entry in materials)
                {
                    if (entry.Value == null || !seen.Add(entry.Value))
                        continue;
                    residentMaterials++;
                    foreach (var channel in entry.Value)
                    {
                        var faces = channel?.Faces;
                        if (faces == null || !seen.Add(channel))
                            continue;
                        foreach (var face in faces)
                        {
                            if (face != null && seen.Add(face))
                                AddBytes(ref bytes, Route3PlanetLoaderPolicy.EstimateMaterialMapNativeBytes(face.Resolution, 1, 1));
                        }
                    }
                }

                foreach (var entry in tiles)
                {
                    if (entry.Value == null || !seen.Add(entry.Value))
                        continue;
                    residentTiles++;
                    var buffer = TileBuffer.GetValue(entry.Value) as NativeArray;
                    if (buffer != null && !buffer.IsDisposed && seen.Add(buffer))
                        AddBytes(ref bytes, buffer.Size);
                }

                if (ReferenceEquals(cache, MyHeightMapLoadingSystem.Static))
                    Route3TelemetryBus.PublishMemorySample(residentHeights, residentMaterials, residentTiles, bytes, gen2Count);
            }
            catch (Exception) { /* A retiring or incompatible cache must not abort the caller. */ }
        }

        private static void AddBytes(ref long total, long bytes)
            => total = bytes > long.MaxValue - total ? long.MaxValue : total + bytes;

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
            int IEqualityComparer<object>.GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
