using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;

namespace Rev.EngineCore
{
    public enum PlanetLoaderSite { GetMaps = 0, GetHeightmap = 1, GetDetailMap = 2 }

    public enum Route3GcDecision
    {
        PassthroughDisabled = 0,
        Suppress = 1,
        CollectThresholdCount = 2,
        CollectThresholdHeap = 3,
        CollectFinalFlush = 4
    }

    public struct Route3GcPolicyConfig
    {
        public static Route3GcPolicyConfig Default { get; } = new Route3GcPolicyConfig(12, 512L * 1024L * 1024L, 1.5, true);

        public int MaxSuppressedBeforeFlush { get; }
        public long HeapGrowthThresholdBytes { get; }
        public double MinSecondsBetweenCollections { get; }
        public bool RunFinalCollectOnSessionReady { get; }

        public Route3GcPolicyConfig(int maxSuppressedBeforeFlush, long heapGrowthThresholdBytes,
            double minSecondsBetweenCollections, bool runFinalCollectOnSessionReady)
        {
            if (maxSuppressedBeforeFlush <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxSuppressedBeforeFlush));
            if (heapGrowthThresholdBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(heapGrowthThresholdBytes));
            if (double.IsNaN(minSecondsBetweenCollections) || double.IsInfinity(minSecondsBetweenCollections)
                || minSecondsBetweenCollections < 0)
                throw new ArgumentOutOfRangeException(nameof(minSecondsBetweenCollections));

            MaxSuppressedBeforeFlush = maxSuppressedBeforeFlush;
            HeapGrowthThresholdBytes = heapGrowthThresholdBytes;
            MinSecondsBetweenCollections = minSecondsBetweenCollections;
            RunFinalCollectOnSessionReady = runFinalCollectOnSessionReady;
        }
    }

    public static class Route3PlanetLoaderPolicy
    {
        public static Route3GcDecision Evaluate(bool optimizationEnabled, long currentManagedBytes, long baselineManagedBytes,
            int suppressedSinceLastCollect, double elapsedSecondsSinceLastCollect, Route3GcPolicyConfig config)
        {
            if (!optimizationEnabled || config.MaxSuppressedBeforeFlush <= 0 || currentManagedBytes < 0
                || baselineManagedBytes < 0 || suppressedSinceLastCollect < 0)
                return Route3GcDecision.PassthroughDisabled;

            // The cooldown limits heap-triggered collections, but cannot extend the hard count cap.
            if (suppressedSinceLastCollect >= config.MaxSuppressedBeforeFlush)
                return Route3GcDecision.CollectThresholdCount;

            if (elapsedSecondsSinceLastCollect >= config.MinSecondsBetweenCollections
                && currentManagedBytes - baselineManagedBytes >= config.HeapGrowthThresholdBytes)
                return Route3GcDecision.CollectThresholdHeap;

            return Route3GcDecision.Suppress;
        }

        public static long EstimateHeightCubemapNativeBytes(int resolution, int faceCount = 6)
            => EstimateNativeBytes(resolution, 2, faceCount);

        public static long EstimateMaterialMapNativeBytes(int resolution, int activeChannelMaps, int faceCount = 6)
            => EstimateNativeBytes(resolution, activeChannelMaps, faceCount);

        private static long EstimateNativeBytes(int resolution, int bytesPerPixelAcrossMaps, int faceCount)
        {
            if (resolution <= 0 || bytesPerPixelAcrossMaps <= 0 || faceCount <= 0)
                return 0;

            long paddedResolution = resolution + 2L;
            long pixelsPerFace = paddedResolution * paddedResolution;
            long multiplier = (long)bytesPerPixelAcrossMaps * faceCount;
            return pixelsPerFace > long.MaxValue / multiplier ? long.MaxValue : pixelsPerFace * multiplier;
        }
    }

    public struct Route3TelemetrySnapshot
    {
        public bool IsPatchActive;
        public bool IsOptimizationEnabled;
        public int PatchedSiteCount;
        public long GetMapsRequests;
        public long GetHeightmapRequests;
        public long GetDetailMapRequests;
        public long SuppressedCount;
        public long ExecutedCount;
        public long FinalFlushCount;
        public long PeakManagedBytes;
        public long ResidentHeightCubemaps;
        public long ResidentMaterialMapSets;
        public long ResidentDitherTilesets;
        public long EstimatedNativeBytes;
        public long LastSampleGen2Count;
    }

    /// <summary>AppDomain-wide DBG-05 counters; snapshots and resets are atomic per field.</summary>
    public static class Route3TelemetryBus
    {
        public const string AppDomainKey = "Rev.EngineCore.Route3.v1";
        private const string BankKey = "CounterBank";
        private static readonly long[] Bank = GetOrCreateBank();

        private enum Slot
        {
            PatchState, OptimizationEnabled, GetMaps, GetHeightmap, GetDetailMap, Suppressed, Executed,
            FinalFlush, PeakManaged, HeightCubemaps, MaterialMapSets, DitherTilesets, NativeBytes, SampleGen2, Count
        }

        public static bool IsPatchActive => (Read(Slot.PatchState) & 1L) != 0;
        public static bool IsOptimizationEnabled => Read(Slot.OptimizationEnabled) != 0;
        public static int PatchedSiteCount => (int)(Read(Slot.PatchState) >> 1);

        public static void SetPatchActive(bool active, int patchedSiteCount)
            => Write(Slot.PatchState, ((long)patchedSiteCount << 1) | (active ? 1L : 0L));

        public static void SetOptimizationEnabled(bool enabled) => Write(Slot.OptimizationEnabled, enabled ? 1L : 0L);

        public static void RecordRequest(PlanetLoaderSite site)
        {
            switch (site)
            {
                case PlanetLoaderSite.GetMaps: Increment(Slot.GetMaps); break;
                case PlanetLoaderSite.GetHeightmap: Increment(Slot.GetHeightmap); break;
                case PlanetLoaderSite.GetDetailMap: Increment(Slot.GetDetailMap); break;
            }
        }

        public static void RecordSuppressed() => Increment(Slot.Suppressed);
        public static void RecordExecuted() => Increment(Slot.Executed);

        public static void RecordFinalFlush()
        {
            Increment(Slot.Executed);
            Increment(Slot.FinalFlush);
        }

        public static void ObserveManagedBytes(long bytes)
        {
            ref long peak = ref Bank[(int)Slot.PeakManaged];
            long observed = Interlocked.Read(ref peak);
            while (bytes > observed)
            {
                long previous = Interlocked.CompareExchange(ref peak, bytes, observed);
                if (previous == observed)
                    break;
                observed = previous;
            }
        }

        public static void PublishMemorySample(long heights, long materials, long tilesets, long nativeBytes, long gen2Count)
        {
            Write(Slot.HeightCubemaps, heights);
            Write(Slot.MaterialMapSets, materials);
            Write(Slot.DitherTilesets, tilesets);
            Write(Slot.NativeBytes, nativeBytes);
            Write(Slot.SampleGen2, gen2Count);
        }

        public static Route3TelemetrySnapshot GetSnapshot()
        {
            long patchState = Read(Slot.PatchState);
            return new Route3TelemetrySnapshot
            {
                IsPatchActive = (patchState & 1L) != 0,
                IsOptimizationEnabled = IsOptimizationEnabled,
                PatchedSiteCount = (int)(patchState >> 1),
                GetMapsRequests = Read(Slot.GetMaps),
                GetHeightmapRequests = Read(Slot.GetHeightmap),
                GetDetailMapRequests = Read(Slot.GetDetailMap),
                SuppressedCount = Read(Slot.Suppressed),
                ExecutedCount = Read(Slot.Executed),
                FinalFlushCount = Read(Slot.FinalFlush),
                PeakManagedBytes = Read(Slot.PeakManaged),
                ResidentHeightCubemaps = Read(Slot.HeightCubemaps),
                ResidentMaterialMapSets = Read(Slot.MaterialMapSets),
                ResidentDitherTilesets = Read(Slot.DitherTilesets),
                EstimatedNativeBytes = Read(Slot.NativeBytes),
                LastSampleGen2Count = Read(Slot.SampleGen2)
            };
        }

        public static void ResetCounters()
        {
            for (int i = (int)Slot.GetMaps; i < Bank.Length; i++)
                Interlocked.Exchange(ref Bank[i], 0);
        }

        public static void ResetForTests()
        {
            // Loaded copies may already have cached this bank; do not replace it.
            ResetCounters();
            SetPatchActive(false, 0);
            SetOptimizationEnabled(true);
        }

        public static string FormatSummary()
        {
            var s = GetSnapshot();
            return string.Format(CultureInfo.InvariantCulture,
                "[ROUTE3 DBG-05] {0} sites={1}/3 requests(maps/height/detail)={2}/{3}/{4} suppressed={5} executed={6} finalFlush={7} "
                + "peakManagedBytes={8} resident(height/material/dither)={9}/{10}/{11} nativeEstimateBytes={12} gen2={13}",
                !s.IsPatchActive ? "inactive" : s.IsOptimizationEnabled ? "enabled" : "observe-only", s.PatchedSiteCount,
                s.GetMapsRequests, s.GetHeightmapRequests, s.GetDetailMapRequests, s.SuppressedCount, s.ExecutedCount,
                s.FinalFlushCount, s.PeakManagedBytes, s.ResidentHeightCubemaps, s.ResidentMaterialMapSets,
                s.ResidentDitherTilesets, s.EstimatedNativeBytes, s.LastSampleGen2Count);
        }

        private static long Read(Slot slot) => Interlocked.Read(ref Bank[(int)slot]);
        private static void Write(Slot slot, long value) => Interlocked.Exchange(ref Bank[(int)slot], value);
        private static void Increment(Slot slot) => Interlocked.Increment(ref Bank[(int)slot]);

        private static long[] GetOrCreateBank()
        {
            lock (string.Intern(AppDomainKey))
            {
                var domain = AppDomain.CurrentDomain;
                var store = domain.GetData(AppDomainKey) as ConcurrentDictionary<string, object>;
                if (store == null)
                {
                    store = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                    domain.SetData(AppDomainKey, store);
                }

                if (!store.TryGetValue(BankKey, out object value))
                {
                    var bank = new long[(int)Slot.Count];
                    bank[(int)Slot.OptimizationEnabled] = 1;
                    store[BankKey] = bank;
                    return bank;
                }

                return (long[])value;
            }
        }
    }
}
