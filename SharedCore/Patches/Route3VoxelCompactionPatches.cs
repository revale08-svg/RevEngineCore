using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Sandbox.Engine.Voxels;

namespace Revale.Core.Layer2
{
    internal static class Route3VoxelCompactionPatches
    {
        private static volatile bool s_registered;
        private static volatile bool s_enabled = true;
        private static Action<object, int, bool> s_resize;
        private static Action<string> s_warn;
        private static int s_warned;
        private static long s_compacted, s_freed, s_skipped, s_errors;

        internal static string Status => Route3VoxelRamCore.FormatCompaction(s_registered, s_enabled,
            Interlocked.Read(ref s_compacted), Interlocked.Read(ref s_freed),
            Interlocked.Read(ref s_skipped), Interlocked.Read(ref s_errors));

        internal static void SetRegistered(bool registered) => s_registered = registered;

        internal static List<PatchTargetSpec> GetPatchTargetSpecs(EngineHookConfig config, Action<string> info, Action<string> warn)
        {
            s_enabled = config.EnableRoute3VoxelCompaction;
            s_warn = warn;
            var specs = new List<PatchTargetSpec>(1);
            const string hook = "MyOctreeStorage.LoadInternal";
            var target = EngineHookIlGuard.Resolve(typeof(MyOctreeStorage), "LoadInternal", typeof(void),
                new[] { typeof(int), typeof(Stream), typeof(bool).MakeByRefType() }, hook, config, info, warn);
            if (target == null)
                return specs;

            var access = Route3VoxelStorageAccess.Instance.Value;
            var resize = EngineHookIlGuard.Resolve(access.DictionaryType, "Resize", typeof(void),
                new[] { typeof(int), typeof(bool) }, "VoxelNativeDictionary.Resize", config, info, warn);
            if (resize == null)
                return specs;

            var dictionary = Expression.Parameter(typeof(object));
            var capacity = Expression.Parameter(typeof(int));
            var rehash = Expression.Parameter(typeof(bool));
            s_resize = Expression.Lambda<Action<object, int, bool>>(
                Expression.Call(Expression.Convert(dictionary, access.DictionaryType), resize, capacity, rehash),
                dictionary, capacity, rehash).Compile();
            specs.Add(new PatchTargetSpec(hook, target, null,
                typeof(Route3VoxelCompactionPatches).GetMethod(nameof(LoadInternalPostfix), BindingFlags.Static | BindingFlags.Public)));
            return specs;
        }

        internal static string Command(string mode, string command)
        {
            mode = mode.Trim();
            if (mode.Equals("on", StringComparison.OrdinalIgnoreCase))
                s_enabled = true;
            else if (mode.Equals("off", StringComparison.OrdinalIgnoreCase))
                s_enabled = false;
            else if (mode.Length != 0 && !mode.Equals("status", StringComparison.OrdinalIgnoreCase))
                return "Usage: " + command + " voxelcompact [status | on | off]";
            return Status;
        }

        // MyStorageBase.Load creates a new octree and calls this before geometry initialization
        // or returning the storage to any caller. Never resize a published storage.
        public static void LoadInternalPostfix(MyOctreeStorage __instance)
        {
            if (!s_registered || !s_enabled || __instance == null)
                return;
            long compacted = 0, freed = 0, skipped = 0, errors = 0;
            try
            {
                var access = Route3VoxelStorageAccess.Instance.Value;
                CompactLeaves(access, access.ContentLeaves(__instance), ref compacted, ref freed, ref skipped, ref errors);
                CompactLeaves(access, access.MaterialLeaves(__instance), ref compacted, ref freed, ref skipped, ref errors);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException)
                    s_enabled = false; // Do not keep requesting native arrays under memory pressure.
                errors++;
                WarnOnce(ex);
            }
            finally
            {
                Interlocked.Add(ref s_compacted, compacted);
                Interlocked.Add(ref s_freed, freed);
                Interlocked.Add(ref s_skipped, skipped);
                Interlocked.Add(ref s_errors, errors);
            }
        }

        private static void CompactLeaves(Route3VoxelStorageAccess access, IDictionary leaves,
            ref long compacted, ref long freed, ref long skipped, ref long errors)
        {
            foreach (object leaf in leaves.Values)
            {
                if (!access.MicroLeafType.IsInstanceOfType(leaf))
                    continue;
                try
                {
                    object dictionary = access.NodesForLeaf(leaf);
                    var before = access.ReadLayout(dictionary);
                    int target = Route3VoxelCompactionCore.ChooseTarget(before);
                    if (target == 0)
                    {
                        skipped++;
                        continue;
                    }

                    // Keen allocates, copies and rehashes into replacements before swapping.
                    s_resize(dictionary, target, false);
                    freed += before.AllocatedBytes - access.ReadLayout(dictionary).AllocatedBytes;
                    compacted++;
                }
                catch (OutOfMemoryException)
                {
                    throw; // Stop this pass; the outer callback restores vanilla for subsequent loads.
                }
                catch (Exception ex)
                {
                    errors++;
                    WarnOnce(ex);
                }
            }
        }

        private static void WarnOnce(Exception ex)
        {
            if (Interlocked.Exchange(ref s_warned, 1) != 0)
                return;
            try { s_warn?.Invoke("Route 3C compaction failed; first error: " + ex.Message); }
            catch { /* Logging must never escape the engine load callback. */ }
        }
    }
}
