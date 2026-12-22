using System;
using System.Globalization;

namespace Revale.Core.Layer2
{
    internal struct VoxelRamStats
    {
        internal long MacroContent, MacroMaterial, ProviderLeaves, EditedLeaves, MicroNodes,
            EntryBytes, BucketBytes, WasteBytes, CachedChunks, SerializedBytes;

        internal void Add(VoxelRamStats other)
        {
            MacroContent += other.MacroContent;
            MacroMaterial += other.MacroMaterial;
            ProviderLeaves += other.ProviderLeaves;
            EditedLeaves += other.EditedLeaves;
            MicroNodes += other.MicroNodes;
            EntryBytes += other.EntryBytes;
            BucketBytes += other.BucketBytes;
            WasteBytes += other.WasteBytes;
            CachedChunks += other.CachedChunks;
            SerializedBytes += other.SerializedBytes;
        }
    }

    internal static class Route3VoxelRamCore
    {
        internal static string Format(string name, VoxelRamStats stats)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0}: macro(c/m)={1}/{2} providerLeaves={3} editedLeaves={4} microNodes={5} " +
                "nativeBytes={6} (entries={7}, buckets={8}) wasteBytes={9} cachedChunks={10} cachedDataBytes={11}",
                name, stats.MacroContent, stats.MacroMaterial, stats.ProviderLeaves, stats.EditedLeaves,
                stats.MicroNodes, stats.EntryBytes + stats.BucketBytes, stats.EntryBytes, stats.BucketBytes,
                stats.WasteBytes, stats.CachedChunks, stats.SerializedBytes);
        }

        internal static string FormatCompaction(bool registered, bool enabled, long compacted, long freed, long skipped, long errors)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "Route 3C load compaction: hook={0} enabled={1} compactedLeaves={2} bytesFreed={3} skippedLeaves={4} errors={5}",
                registered ? "registered" : "unavailable", enabled ? "on" : "off", compacted, freed, skipped, errors);
        }
    }
}
