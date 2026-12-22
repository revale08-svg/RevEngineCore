using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using Sandbox;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;

namespace Revale.Core.Layer2
{
    internal static class Route3VoxelRamProfiler
    {
        private sealed class ProfilerAccess
        {
            private static readonly Type Storage = typeof(MyStorageBase);
            private static readonly Type Octree = typeof(MyOctreeStorage);
            internal readonly Route3VoxelStorageAccess Leaves = Route3VoxelStorageAccess.Instance.Value;
            internal readonly Func<MyStorageBase, FastResourceLock> StorageLock =
                Route3VoxelStorageAccess.CreateReader<MyStorageBase, FastResourceLock>(Storage, "StorageLock", typeof(FastResourceLock));
            internal readonly Func<MyStorageBase, object> CompressedDataLock =
                Route3VoxelStorageAccess.CreateReader<MyStorageBase, object>(Storage, "m_compressedDataLock", typeof(object));
            internal readonly Func<MyStorageBase, byte[]> CachedData =
                Route3VoxelStorageAccess.CreateReader<MyStorageBase, byte[]>(Storage, "m_cachedData", typeof(byte[]));
            internal readonly Func<MyStorageBase, object> CachedChunks =
                Route3VoxelStorageAccess.CreateReader<MyStorageBase, object>(Storage, "m_cachedChunks");
            internal readonly Func<MyOctreeStorage, IDictionary> ContentNodes = MacroNodes("m_contentNodes");
            internal readonly Func<MyOctreeStorage, IDictionary> MaterialNodes = MacroNodes("m_materialNodes");

            private static Func<MyOctreeStorage, IDictionary> MacroNodes(string name)
            {
                var node = Octree.Assembly.GetType(Octree.Namespace + ".MyOctreeNode", true);
                var nodes = typeof(Dictionary<,>).MakeGenericType(typeof(ulong), node);
                return Route3VoxelStorageAccess.CreateReader<MyOctreeStorage, IDictionary>(Octree, name, nodes);
            }
        }

        private static readonly Lazy<ProfilerAccess> Access = new Lazy<ProfilerAccess>(() => new ProfilerAccess());

        internal static void Request(string args, string command, Action<string> reply, Action<string> warn)
        {
            string mode = args.Trim();
            bool planetsOnly = mode.Equals("planets", StringComparison.OrdinalIgnoreCase);
            string detail = null;
            int separator = mode.IndexOfAny(new[] { ' ', '\t' });
            if (separator >= 0 && mode.Substring(0, separator).Equals("detail", StringComparison.OrdinalIgnoreCase))
                detail = mode.Substring(separator + 1).Trim().Trim('"');
            if (mode.Length != 0 && !planetsOnly && string.IsNullOrWhiteSpace(detail))
            {
                reply("Usage: " + command + " voxelram [planets | detail <StorageName>]");
                return;
            }

            var game = MySandboxGame.Static;
            var session = MySession.Static;
            if (game == null || session == null)
            {
                reply("Voxel RAM profiler: no loaded session.");
                return;
            }

            // VoxelMaps.Instances is a live view of the entity registry, owned by the update thread.
            if (Thread.CurrentThread == game.UpdateThread)
                ReportSafely();
            else
                game.Invoke(ReportSafely, "RevaleCore.VoxelRam");

            void ReportSafely()
            {
                // ProcessInvoke does not catch callback exceptions. A failed reply (e.g. a
                // disconnected Torch caller) must not escape onto the simulation thread.
                try { Report(session, planetsOnly, detail, reply); }
                catch (Exception ex) { warn("Voxel RAM command failed: " + ex.Message); }
            }
        }

        private static void Report(MySession session, bool planetsOnly, string detail, Action<string> reply)
        {
            if (!ReferenceEquals(session, MySession.Static) || !session.Ready)
            {
                reply("Voxel RAM profiler: no ready session.");
                return;
            }

            var seen = new HashSet<MyOctreeStorage>();
            var rows = new List<string>();
            VoxelRamStats total = default;
            int measured = 0;
            int skipped = 0;
            try
            {
                var access = Access.Value;
                foreach (var voxel in session.VoxelMaps.Instances)
                {
                    if (voxel == null || !voxel.InScene || voxel.Closed || voxel.MarkedForClose ||
                        (planetsOnly && !(voxel is MyPlanet)) ||
                        (detail != null && !string.Equals(detail, voxel.StorageName, StringComparison.OrdinalIgnoreCase)) ||
                        !(voxel.Storage is MyOctreeStorage storage) || !seen.Add(storage))
                        continue;

                    if (!TryMeasure(access, storage, out var stats))
                    {
                        skipped++;
                        continue;
                    }
                    total.Add(stats);
                    measured++;
                    if (planetsOnly || detail != null)
                        rows.Add(Route3VoxelRamCore.Format(voxel.StorageName ?? "(unnamed)", stats));
                }
            }
            catch (Exception ex)
            {
                reply("Voxel RAM profiler unavailable: " + ex.Message);
                return;
            }

            foreach (string row in rows)
                reply(row);
            if (detail != null && seen.Count == 0)
                reply("No loaded octree storage named '" + detail + "'.");
            else
                reply(Route3VoxelRamCore.Format("Total (" + measured + " unique storages, " + skipped + " closing)", total));
            reply(Route3VoxelCompactionPatches.Status);
        }

        private static bool TryMeasure(ProfilerAccess access, MyOctreeStorage storage, out VoxelRamStats stats)
        {
            stats = default;
            // MyOctreeStorage.CloseInternal disposes leaves AFTER base releases its exclusive
            // lock. Pin first to keep Close from disposing them; release the lock before unpin.
            using (var pin = storage.Pin())
            {
                if (!pin.Valid)
                    return false;
                using (access.StorageLock(storage).AcquireSharedUsing())
                {
                    if (storage.Closed)
                        return false;
                    stats.MacroContent = access.ContentNodes(storage).Count;
                    stats.MacroMaterial = access.MaterialNodes(storage).Count;
                    CountLeaves(access.Leaves, access.Leaves.ContentLeaves(storage), ref stats);
                    CountLeaves(access.Leaves, access.Leaves.MaterialLeaves(storage), ref stats);
                    // CachedChunksCount takes the concurrent dictionary's own read lock.
                    stats.CachedChunks = access.CachedChunks(storage) == null ? 0 : storage.CachedChunksCount;
                    lock (access.CompressedDataLock(storage))
                        stats.SerializedBytes = access.CachedData(storage)?.Length ?? 0;
                    return true;
                }
            }
        }

        private static void CountLeaves(Route3VoxelStorageAccess access, IDictionary leaves, ref VoxelRamStats stats)
        {
            foreach (object leaf in leaves.Values)
            {
                if (access.ProviderLeafType.IsInstanceOfType(leaf))
                    stats.ProviderLeaves++;
                else if (access.MicroLeafType.IsInstanceOfType(leaf))
                {
                    var layout = access.ReadLayout(access.NodesForLeaf(leaf));
                    if ((layout.EntrySlots != 0 || layout.BucketSlots != 0 || layout.AllocatedBytes != 0 ||
                        layout.OccupiedSpan != 0 || layout.LiveCount != 0) && !layout.IsAllocatedLayoutValid)
                        throw new InvalidOperationException("Unexpected Keen native voxel dictionary layout.");
                    stats.EditedLeaves++;
                    stats.MicroNodes += layout.LiveCount;
                    stats.EntryBytes += layout.EntryBytes;
                    stats.BucketBytes += layout.BucketBytes;
                    stats.WasteBytes += Route3VoxelCompactionCore.WasteBytes(layout);
                }
            }
        }
    }
}
