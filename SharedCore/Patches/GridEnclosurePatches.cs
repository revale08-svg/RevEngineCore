using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Rev.EngineCore;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.ModAPI;
using VRage.Collections;
using VRage.Game.Entity;
using VRageMath;

namespace Revale.Core.Layer2
{
    /// <summary>
    /// Route 7A unified GridEnclosureService core, linked into BOTH RevEngineCore (Harmony 2.4.2)
    /// and RevEngineCoreTorch (PatchManager). ZERO Harmony, ZERO Torch references.
    ///
    /// Host contract: apply <see cref="GetPatchTargetSpecs"/>, call <see cref="SetActive"/>(true) and
    /// <see cref="RegisterBusSampler"/>, register <see cref="HandleChannelMessage"/> on ModAPI channel
    /// <see cref="GridEnclosureCodec.ChannelId"/> (49217), and call <see cref="ResetSessionState"/> on unload.
    /// MyGridGasSystem exists only on the server with oxygen + pressurization enabled; everywhere else
    /// queries stay unhandled and Layer-1 falls back to its ModAPI sampler.
    /// </summary>
    public static class GridEnclosurePatches
    {
        public const int ExpectedPatchCount = 3;

        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags InstancePublic = BindingFlags.Instance | BindingFlags.Public;
        private const BindingFlags StaticPublic = BindingFlags.Static | BindingFlags.Public;

        private sealed class GridState
        {
            public long Version;
            public MyCubeGrid Grid;
        }

        private struct SampleAccumulator
        {
            public bool FoundAirtight;
            public float BestAirtightO2;
            public ushort AirtightRoomId;
            public int AirtightCellCount;
            public bool FoundOpen;
            public float BestAmbientO2;
            public ushort OpenRoomId;
            public int OpenCellCount;
        }

        private static readonly FieldInfo RoomsField =
            typeof(MyGridGasSystem).GetField("m_rooms", InstanceNonPublic);

        private static readonly PropertyInfo GasSystemGridProperty =
            typeof(MyUpdateableGridSystem).GetProperty("Grid", InstanceAny);

        private static readonly Func<MyGridGasSystem, MyCubeGrid> GasSystemGridGetter =
            CreateGasSystemGridGetter(GasSystemGridProperty);

        private static readonly Func<long, int, int, int, int, int, int, long[], bool> SamplerDelegate =
            SampleExteriorInto;

        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<long, GridState> Grids = new Dictionary<long, GridState>();

        // Sim-thread only: postfix and broadcast both run on the game update thread.
        private static readonly long[] PushBuffer = new long[GridEnclosureCodec.PushPayloadLength];

        private static volatile bool _active;
        private static int _resolvedSpecCount;
        private static int _warned;
        private static Action<string> _logWarn;

        public static bool IsPatched
        {
            get
            {
                return _active
                    && _resolvedSpecCount == ExpectedPatchCount
                    && RoomsField != null
                    && GasSystemGridProperty != null;
            }
        }

        public static List<PatchTargetSpec> GetPatchTargetSpecs(Action<string> logWarn)
        {
            _logWarn = logWarn;
            var specs = new List<PatchTargetSpec>(ExpectedPatchCount);

            AddTargetSpec(
                specs,
                "MyGridGasSystem.OnBackgroundTaskFinished",
                typeof(MyGridGasSystem).GetMethod("OnBackgroundTaskFinished", InstanceNonPublic, null, Type.EmptyTypes, null),
                null,
                typeof(GridEnclosurePatches).GetMethod(nameof(GasSystemBackgroundTaskFinishedPostfix), StaticPublic),
                logWarn);

            AddTargetSpec(
                specs,
                "MyGridGasSystem.OnGridClosing",
                typeof(MyGridGasSystem).GetMethod("OnGridClosing", InstancePublic, null, new[] { typeof(bool) }, null),
                typeof(GridEnclosurePatches).GetMethod(nameof(GasSystemOnGridClosingPrefix), StaticPublic),
                null,
                logWarn);

            AddTargetSpec(
                specs,
                "MyGridGasSystem.Clear",
                typeof(MyGridGasSystem).GetMethod("Clear", InstancePublic, null, Type.EmptyTypes, null),
                null,
                typeof(GridEnclosurePatches).GetMethod(nameof(GasSystemClearPostfix), StaticPublic),
                logWarn);

            if (RoomsField == null)
            {
                logWarn?.Invoke("MyGridGasSystem.m_rooms field not found; enclosure snapshots disabled.");
            }

            if (GasSystemGridProperty == null)
            {
                logWarn?.Invoke("MyUpdateableGridSystem.Grid property not found; enclosure snapshots disabled.");
            }

            _resolvedSpecCount = specs.Count;
            return specs;
        }

        public static void SetActive(bool active)
        {
            _active = active;
            GridEnclosureBus.SetServiceActive(active);
        }

        public static bool RegisterBusSampler()
        {
            return GridEnclosureBus.RegisterCellSampler(SamplerDelegate);
        }

        public static void ResetSessionState()
        {
            lock (SyncRoot)
            {
                foreach (KeyValuePair<long, GridState> kvp in Grids)
                {
                    GridEnclosureBus.RemoveGrid(kvp.Key);
                }

                Grids.Clear();
            }

            Interlocked.Exchange(ref _warned, 0);
        }

        // ==================== Verified SE 1.211 Static Patch Callbacks ====================

        public static void GasSystemBackgroundTaskFinishedPostfix(MyGridGasSystem __instance)
        {
            if (!_active || __instance == null)
            {
                return;
            }

            try
            {
                PublishFromGasSystem(__instance);
            }
            catch (Exception ex)
            {
                WarnOnce("Enclosure snapshot failed: " + ex.Message);
            }
        }

        public static void GasSystemOnGridClosingPrefix(MyGridGasSystem __instance)
        {
            if (__instance == null)
            {
                return;
            }

            try
            {
                MyCubeGrid grid = GetGasSystemGrid(__instance);
                if (grid == null)
                {
                    return;
                }

                long gridId = grid.EntityId;
                lock (SyncRoot)
                {
                    Grids.Remove(gridId);
                }

                GridEnclosureBus.RemoveGrid(gridId);
            }
            catch (Exception ex)
            {
                WarnOnce("Enclosure grid eviction failed: " + ex.Message);
            }
        }

        /// <summary>
        /// SE 1.211 <c>MyGridGasSystem.Clear()</c> nulls <c>m_rooms</c>/<c>m_cubeRoom</c> without running
        /// <c>OnBackgroundTaskFinished</c> (e.g. last Air Vent removed). Publish an empty snapshot so the
        /// bus never keeps a stale airtight room. Grid closing is already evicted by the OnGridClosing prefix.
        /// </summary>
        public static void GasSystemClearPostfix(MyGridGasSystem __instance)
        {
            if (!_active || __instance == null)
            {
                return;
            }

            try
            {
                MyCubeGrid grid = GetGasSystemGrid(__instance);
                if (grid == null || grid.Closed || grid.MarkedForClose || !grid.InScene
                    || grid.GridSystems == null || !ReferenceEquals(grid.GridSystems.GasSystem, __instance))
                {
                    return;
                }

                long gridId = grid.EntityId;
                long version = BumpVersion(gridId, grid);
                PublishAndBroadcast(
                    new GridEnclosureSnapshot(gridId, version, DateTime.UtcNow.Ticks, false, Array.Empty<GridEnclosureRoomRecord>()));
            }
            catch (Exception ex)
            {
                WarnOnce("Enclosure clear snapshot failed: " + ex.Message);
            }
        }

        // ==================== Channel 49217 ====================

        /// <summary>
        /// Answers a <c>long[12]</c> query in place. Pushes (<c>long[2]</c>) and malformed payloads are ignored.
        /// Leaves <see cref="GridEnclosureCodec.FlagHandled"/> clear when no gas system exists.
        /// </summary>
        public static void HandleChannelMessage(object payload)
        {
            long[] buf = payload as long[];
            if (buf == null || buf.Length != GridEnclosureCodec.QueryPayloadLength || !_active)
            {
                return;
            }

            long gridId;
            int minX, minY, minZ, maxX, maxY, maxZ;
            if (!GridEnclosureCodec.TryDecodeQueryRequest(buf, out gridId, out minX, out minY, out minZ, out maxX, out maxY, out maxZ))
            {
                return;
            }

            GridEnclosureBus.RecordChannelQuery();
            SampleExteriorInto(gridId, minX, minY, minZ, maxX, maxY, maxZ, buf);
        }

        private static bool SampleExteriorInto(
            long gridId,
            int minX,
            int minY,
            int minZ,
            int maxX,
            int maxY,
            int maxZ,
            long[] buf)
        {
            if (!_active || buf == null || buf.Length != GridEnclosureCodec.QueryPayloadLength)
            {
                return false;
            }

            try
            {
                MyCubeGrid grid = ResolveGrid(gridId);
                if (grid == null)
                {
                    return false;
                }

                MyGridGasSystem gas = grid.GridSystems != null ? grid.GridSystems.GasSystem : null;
                if (gas == null)
                {
                    return false;
                }

                long version = GetVersion(gridId);
                if (((VRage.Game.ModAPI.IMyGridGasSystem)gas).IsProcessingData)
                {
                    GridEnclosureCodec.WriteQueryResponse(buf, version, true, false, true, 0, 0, 0f);
                    return true;
                }

                float gridSize = grid.GridSize;
                var acc = new SampleAccumulator();

                if (minX == maxX && minY == maxY && minZ == maxZ)
                {
                    // Point query: the cell itself (e.g. a character or sensor position).
                    SampleCell(gas, gridSize, minX, minY, minZ, ref acc);
                }
                else
                {
                    // Exterior face shell strictly outside min..max, identical to the Layer-1 ModAPI sampler.
                    for (int y = minY; y <= maxY; y++)
                    {
                        for (int z = minZ; z <= maxZ; z++)
                        {
                            SampleCell(gas, gridSize, minX - 1, y, z, ref acc);
                            SampleCell(gas, gridSize, maxX + 1, y, z, ref acc);
                        }
                    }

                    for (int x = minX; x <= maxX; x++)
                    {
                        for (int z = minZ; z <= maxZ; z++)
                        {
                            SampleCell(gas, gridSize, x, minY - 1, z, ref acc);
                            SampleCell(gas, gridSize, x, maxY + 1, z, ref acc);
                        }
                    }

                    for (int x = minX; x <= maxX; x++)
                    {
                        for (int y = minY; y <= maxY; y++)
                        {
                            SampleCell(gas, gridSize, x, y, minZ - 1, ref acc);
                            SampleCell(gas, gridSize, x, y, maxZ + 1, ref acc);
                        }
                    }
                }

                if (acc.FoundAirtight)
                {
                    GridEnclosureCodec.WriteQueryResponse(
                        buf, version, true, true, false, acc.AirtightRoomId, acc.AirtightCellCount, acc.BestAirtightO2);
                }
                else
                {
                    GridEnclosureCodec.WriteQueryResponse(
                        buf, version, true, false, false, acc.OpenRoomId, acc.OpenCellCount, acc.BestAmbientO2);
                }

                return true;
            }
            catch (Exception ex)
            {
                WarnOnce("Enclosure query failed for grid " + gridId + ": " + ex.Message);
                return false;
            }
        }

        private static void SampleCell(MyGridGasSystem gas, float gridSize, int x, int y, int z, ref SampleAccumulator acc)
        {
            Vector3I cell = new Vector3I(x, y, z);
            MyOxygenRoom room = gas.GetOxygenRoomForCubeGridPosition(ref cell);
            if (room == null)
            {
                return;
            }

            if (room.IsAirtight)
            {
                float o2 = ComputeRoomOxygen(room, gridSize);
                if (!acc.FoundAirtight || o2 > acc.BestAirtightO2)
                {
                    acc.FoundAirtight = true;
                    acc.BestAirtightO2 = o2;
                    acc.AirtightRoomId = GridEnclosureCodec.MapRoomIndexToUshort(room.Index);
                    acc.AirtightCellCount = room.BlockCount;
                }
            }
            else
            {
                float env = GridEnclosureCodec.SanitizeOxygen(room.EnvironmentOxygen);
                if (!acc.FoundOpen || env > acc.BestAmbientO2)
                {
                    acc.FoundOpen = true;
                    acc.BestAmbientO2 = env;
                    acc.OpenRoomId = GridEnclosureCodec.MapRoomIndexToUshort(room.Index);
                    acc.OpenCellCount = room.BlockCount;
                }
            }
        }

        // ==================== Snapshot publication ====================

        private static void PublishFromGasSystem(MyGridGasSystem gas)
        {
            MyCubeGrid grid = GetGasSystemGrid(gas);
            if (grid == null || grid.Closed || grid.MarkedForClose || !grid.InScene)
            {
                return;
            }

            if (grid.GridSystems == null || !ReferenceEquals(grid.GridSystems.GasSystem, gas))
            {
                return;
            }

            if (((VRage.Game.ModAPI.IMyGridGasSystem)gas).IsProcessingData || RoomsField == null)
            {
                return;
            }

            var rooms = RoomsField.GetValue(gas) as MyConcurrentList<MyOxygenRoom>;
            if (rooms == null)
            {
                return;
            }

            float gridSize = grid.GridSize;
            int count = rooms.Count;
            GridEnclosureRoomRecord[] records = count > 0
                ? new GridEnclosureRoomRecord[count]
                : Array.Empty<GridEnclosureRoomRecord>();

            int n = 0;
            // Struct ConcurrentEnumerator holds the list's shared lock; never calls GetRooms() (which allocates cell sets).
            foreach (MyOxygenRoom room in rooms)
            {
                if (room == null)
                {
                    continue;
                }

                if (n >= records.Length)
                {
                    break;
                }

                Vector3I seed = room.StartingPosition;
                records[n++] = new GridEnclosureRoomRecord(
                    room.Index,
                    room.IsAirtight,
                    room.BlockCount,
                    ComputeRoomOxygen(room, gridSize),
                    room.EnvironmentOxygen,
                    seed.X,
                    seed.Y,
                    seed.Z);
            }

            if (n < records.Length)
            {
                Array.Resize(ref records, n);
            }

            long gridId = grid.EntityId;
            long version = BumpVersion(gridId, grid);
            PublishAndBroadcast(new GridEnclosureSnapshot(gridId, version, DateTime.UtcNow.Ticks, false, records));
        }

        private static long BumpVersion(long gridId, MyCubeGrid grid)
        {
            lock (SyncRoot)
            {
                GridState state;
                if (!Grids.TryGetValue(gridId, out state))
                {
                    state = new GridState();
                    Grids[gridId] = state;
                }

                state.Version++;
                state.Grid = grid;
                return state.Version;
            }
        }

        // Sim-thread only: shares PushBuffer.
        private static void PublishAndBroadcast(GridEnclosureSnapshot snapshot)
        {
            GridEnclosureBus.PublishSnapshot(snapshot);
            GridEnclosureBus.RecordSnapshotBuild();
            GridEnclosureBus.NotifyTopologyChanged(snapshot.GridId, snapshot.Version);

            MyAPIUtilities utilities = MyAPIUtilities.Static;
            if (utilities != null && GridEnclosureCodec.EncodePush(PushBuffer, snapshot.GridId, snapshot.Version))
            {
                utilities.SendModMessage(GridEnclosureCodec.ChannelId, PushBuffer);
                GridEnclosureBus.RecordChannelPush();
            }
        }

        private static float ComputeRoomOxygen(MyOxygenRoom room, float gridSize)
        {
            if (room.BlockCount <= 0 || gridSize <= 0f)
            {
                return 0f;
            }

            return GridEnclosureCodec.SanitizeOxygen(room.OxygenLevel(gridSize));
        }

        private static MyCubeGrid ResolveGrid(long gridId)
        {
            MyCubeGrid grid = null;
            lock (SyncRoot)
            {
                GridState state;
                if (Grids.TryGetValue(gridId, out state))
                {
                    grid = state.Grid;
                }
            }

            if (grid == null)
            {
                MyEntity entity;
                if (MyEntities.TryGetEntityById(gridId, out entity))
                {
                    grid = entity as MyCubeGrid;
                }
            }

            if (grid == null || !grid.InScene || grid.Closed || grid.MarkedForClose)
            {
                return null;
            }

            return grid;
        }

        private static long GetVersion(long gridId)
        {
            lock (SyncRoot)
            {
                GridState state;
                return Grids.TryGetValue(gridId, out state) ? state.Version : 0L;
            }
        }

        private static MyCubeGrid GetGasSystemGrid(MyGridGasSystem gas)
        {
            if (GasSystemGridGetter != null)
            {
                return GasSystemGridGetter(gas);
            }

            return GasSystemGridProperty != null
                ? GasSystemGridProperty.GetValue(gas, null) as MyCubeGrid
                : null;
        }

        private static void WarnOnce(string message)
        {
            if (Interlocked.CompareExchange(ref _warned, 1, 0) == 0)
            {
                _logWarn?.Invoke(message);
            }
        }

        private static void AddTargetSpec(
            List<PatchTargetSpec> specs,
            string name,
            MethodBase target,
            MethodInfo prefix,
            MethodInfo postfix,
            Action<string> logWarn)
        {
            if (target == null)
            {
                logWarn?.Invoke("Target method not found for SE 1.211 patch: " + name);
                return;
            }

            if (prefix == null && postfix == null)
            {
                logWarn?.Invoke("Patch callback missing for target: " + name);
                return;
            }

            specs.Add(new PatchTargetSpec(name, target, prefix, postfix));
        }

        private static Func<MyGridGasSystem, MyCubeGrid> CreateGasSystemGridGetter(PropertyInfo property)
        {
            if (property == null)
            {
                return null;
            }

            try
            {
                MethodInfo getter = property.GetGetMethod(true);
                if (getter != null)
                {
                    return (Func<MyGridGasSystem, MyCubeGrid>)Delegate.CreateDelegate(
                        typeof(Func<MyGridGasSystem, MyCubeGrid>),
                        getter);
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
