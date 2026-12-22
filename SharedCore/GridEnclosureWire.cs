using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Rev.EngineCore
{
    /// <summary>
    /// One oxygen room captured from a grid gas system rebuild (Route 7A, BT-1/BT-5/BT-6).
    /// <see cref="RoomId"/> is always derived from <see cref="RawRoomIndex"/> through
    /// <see cref="GridEnclosureCodec.MapRoomIndexToUshort"/> so records and channel replies agree.
    /// </summary>
    public struct GridEnclosureRoomRecord
    {
        public readonly ushort RoomId;
        public readonly int RawRoomIndex;
        public readonly bool IsAirtight;
        public readonly int CellCount;
        public readonly float OxygenLevel;
        public readonly float EnvironmentOxygen;
        public readonly int SeedX;
        public readonly int SeedY;
        public readonly int SeedZ;

        public GridEnclosureRoomRecord(
            int rawRoomIndex,
            bool isAirtight,
            int cellCount,
            float oxygenLevel,
            float environmentOxygen,
            int seedX,
            int seedY,
            int seedZ)
        {
            RoomId = GridEnclosureCodec.MapRoomIndexToUshort(rawRoomIndex);
            RawRoomIndex = rawRoomIndex;
            IsAirtight = isAirtight;
            CellCount = cellCount < 0 ? 0 : cellCount;
            OxygenLevel = GridEnclosureCodec.SanitizeOxygen(oxygenLevel);
            EnvironmentOxygen = GridEnclosureCodec.SanitizeOxygen(environmentOxygen);
            SeedX = seedX;
            SeedY = seedY;
            SeedZ = seedZ;
        }
    }

    /// <summary>
    /// Immutable per-grid enclosure snapshot published after every completed airtightness rebuild.
    /// The constructor takes ownership of <paramref name="rooms"/>; callers must not mutate it afterwards.
    /// </summary>
    public sealed class GridEnclosureSnapshot
    {
        public GridEnclosureSnapshot(
            long gridId,
            long version,
            long updatedUtcTicks,
            bool isProcessingData,
            GridEnclosureRoomRecord[] rooms)
        {
            GridId = gridId;
            Version = version;
            UpdatedUtcTicks = updatedUtcTicks;
            IsProcessingData = isProcessingData;
            Rooms = rooms ?? Array.Empty<GridEnclosureRoomRecord>();

            int airtight = 0;
            for (int i = 0; i < Rooms.Length; i++)
            {
                if (Rooms[i].IsAirtight)
                {
                    airtight++;
                }
            }

            AirtightRoomCount = airtight;
        }

        public long GridId { get; }

        public long Version { get; }

        public long UpdatedUtcTicks { get; }

        public bool IsProcessingData { get; }

        public int AirtightRoomCount { get; }

        public GridEnclosureRoomRecord[] Rooms { get; }

        public bool TryFindRoom(ushort roomId, out GridEnclosureRoomRecord room)
        {
            for (int i = 0; i < Rooms.Length; i++)
            {
                if (Rooms[i].RoomId == roomId)
                {
                    room = Rooms[i];
                    return true;
                }
            }

            room = default(GridEnclosureRoomRecord);
            return false;
        }
    }

    /// <summary>
    /// Pure wire codec for ModAPI channel 49217.
    /// Query <c>long[12]</c>: [0] gridId, [1..3] min XYZ, [4..6] max XYZ (inputs);
    /// [7] version, [8] flags, [9] roomId, [10] cellCount, [11] oxygen x10000 (outputs).
    /// Push <c>long[2]</c>: [0] gridId, [1] version.
    /// </summary>
    public static class GridEnclosureCodec
    {
        public const long ChannelId = 49217L;
        public const int QueryPayloadLength = 12;
        public const int PushPayloadLength = 2;

        public const int SlotGridId = 0;
        public const int SlotMinX = 1;
        public const int SlotMinY = 2;
        public const int SlotMinZ = 3;
        public const int SlotMaxX = 4;
        public const int SlotMaxY = 5;
        public const int SlotMaxZ = 6;
        public const int SlotVersion = 7;
        public const int SlotFlags = 8;
        public const int SlotRoomId = 9;
        public const int SlotCellCount = 10;
        public const int SlotOxygen = 11;

        public const int PushSlotGridId = 0;
        public const int PushSlotVersion = 1;

        public const long FlagHandled = 1L << 0;
        public const long FlagAirtight = 1L << 1;
        public const long FlagProcessing = 1L << 2;

        public const long OxygenScale = 10000L;

        /// <summary>
        /// Maps a raw <c>MyOxygenRoom.Index</c> into 16 bits. Indices &lt;= 0 (exterior/top room) map to 0;
        /// positive indices wrap deterministically into 1..65535 so an interior room never aliases 0.
        /// </summary>
        public static ushort MapRoomIndexToUshort(int rawIndex)
        {
            if (rawIndex <= 0)
            {
                return 0;
            }

            return (ushort)(((rawIndex - 1) % 65535) + 1);
        }

        public static float SanitizeOxygen(float oxygenLevel)
        {
            if (float.IsNaN(oxygenLevel) || float.IsInfinity(oxygenLevel) || oxygenLevel <= 0f)
            {
                return 0f;
            }

            return oxygenLevel >= 1f ? 1f : oxygenLevel;
        }

        public static long EncodeOxygenMilli(float oxygenLevel)
        {
            float clamped = SanitizeOxygen(oxygenLevel);
            return (long)Math.Round((double)clamped * OxygenScale, MidpointRounding.AwayFromZero);
        }

        public static float DecodeOxygenMilli(long milli)
        {
            if (milli <= 0L)
            {
                return 0f;
            }

            if (milli >= OxygenScale)
            {
                return 1f;
            }

            return (float)((double)milli / OxygenScale);
        }

        public static bool EncodeQueryRequest(
            long[] buf,
            long gridId,
            int minX,
            int minY,
            int minZ,
            int maxX,
            int maxY,
            int maxZ)
        {
            if (buf == null || buf.Length != QueryPayloadLength)
            {
                return false;
            }

            buf[SlotGridId] = gridId;
            buf[SlotMinX] = minX;
            buf[SlotMinY] = minY;
            buf[SlotMinZ] = minZ;
            buf[SlotMaxX] = maxX;
            buf[SlotMaxY] = maxY;
            buf[SlotMaxZ] = maxZ;
            Array.Clear(buf, SlotVersion, QueryPayloadLength - SlotVersion);
            return true;
        }

        /// <summary>
        /// Reads the input half of a query. Fails for wrong lengths, zero grid IDs, coordinates outside
        /// <see cref="int"/>, or inverted bounds so the responder leaves the buffer unhandled.
        /// </summary>
        public static bool TryDecodeQueryRequest(
            long[] buf,
            out long gridId,
            out int minX,
            out int minY,
            out int minZ,
            out int maxX,
            out int maxY,
            out int maxZ)
        {
            gridId = 0L;
            minX = minY = minZ = maxX = maxY = maxZ = 0;

            if (buf == null || buf.Length != QueryPayloadLength || buf[SlotGridId] == 0L)
            {
                return false;
            }

            for (int i = SlotMinX; i <= SlotMaxZ; i++)
            {
                if (buf[i] < int.MinValue || buf[i] > int.MaxValue)
                {
                    return false;
                }
            }

            int x0 = (int)buf[SlotMinX];
            int y0 = (int)buf[SlotMinY];
            int z0 = (int)buf[SlotMinZ];
            int x1 = (int)buf[SlotMaxX];
            int y1 = (int)buf[SlotMaxY];
            int z1 = (int)buf[SlotMaxZ];
            if (x0 > x1 || y0 > y1 || z0 > z1)
            {
                return false;
            }

            gridId = buf[SlotGridId];
            minX = x0;
            minY = y0;
            minZ = z0;
            maxX = x1;
            maxY = y1;
            maxZ = z1;
            return true;
        }

        public static bool WriteQueryResponse(
            long[] buf,
            long version,
            bool handled,
            bool isAirtight,
            bool isProcessing,
            ushort roomId,
            int cellCount,
            float oxygenLevel)
        {
            if (buf == null || buf.Length != QueryPayloadLength)
            {
                return false;
            }

            long flags = 0L;
            if (handled)
            {
                flags |= FlagHandled;
            }

            if (isAirtight)
            {
                flags |= FlagAirtight;
            }

            if (isProcessing)
            {
                flags |= FlagProcessing;
            }

            buf[SlotVersion] = version;
            buf[SlotFlags] = flags;
            buf[SlotRoomId] = roomId;
            buf[SlotCellCount] = cellCount < 0 ? 0 : cellCount;
            buf[SlotOxygen] = EncodeOxygenMilli(oxygenLevel);
            return true;
        }

        public static bool TryDecodeQueryResponse(
            long[] buf,
            out long version,
            out bool isAirtight,
            out bool isProcessing,
            out ushort roomId,
            out int cellCount,
            out float oxygenLevel)
        {
            version = 0L;
            isAirtight = false;
            isProcessing = false;
            roomId = 0;
            cellCount = 0;
            oxygenLevel = 0f;

            if (buf == null || buf.Length != QueryPayloadLength)
            {
                return false;
            }

            long flags = buf[SlotFlags];
            if ((flags & FlagHandled) == 0L)
            {
                return false;
            }

            version = buf[SlotVersion];
            isAirtight = (flags & FlagAirtight) != 0L;
            isProcessing = (flags & FlagProcessing) != 0L;
            roomId = (ushort)(buf[SlotRoomId] & 0xFFFFL);

            long cells = buf[SlotCellCount];
            cellCount = cells <= 0L ? 0 : (cells >= int.MaxValue ? int.MaxValue : (int)cells);
            oxygenLevel = DecodeOxygenMilli(buf[SlotOxygen]);
            return true;
        }

        public static bool EncodePush(long[] buf, long gridId, long version)
        {
            if (buf == null || buf.Length != PushPayloadLength)
            {
                return false;
            }

            buf[PushSlotGridId] = gridId;
            buf[PushSlotVersion] = version;
            return true;
        }

        public static bool TryDecodePush(long[] buf, out long gridId, out long version)
        {
            gridId = 0L;
            version = 0L;

            if (buf == null || buf.Length != PushPayloadLength || buf[PushSlotGridId] == 0L)
            {
                return false;
            }

            gridId = buf[PushSlotGridId];
            version = buf[PushSlotVersion];
            return true;
        }
    }

    /// <summary>
    /// Point-in-time copy of the zero-allocation enclosure counters.
    /// </summary>
    public struct GridEnclosureTelemetrySnapshot
    {
        public readonly long SnapshotBuilds;
        public readonly long ChannelQueries;
        public readonly long ChannelPushes;
        public readonly long PoolHits;
        public readonly long PoolMisses;

        public GridEnclosureTelemetrySnapshot(
            long snapshotBuilds,
            long channelQueries,
            long channelPushes,
            long poolHits,
            long poolMisses)
        {
            SnapshotBuilds = snapshotBuilds;
            ChannelQueries = channelQueries;
            ChannelPushes = channelPushes;
            PoolHits = poolHits;
            PoolMisses = poolMisses;
        }
    }

    /// <summary>
    /// Cross-assembly AppDomain store for Route 7A enclosure snapshots, the Layer-2 cell sampler,
    /// topology-change subscribers, and telemetry, using a BCL-only
    /// <see cref="ConcurrentDictionary{TKey, TValue}"/> stored under an AppDomain key.
    ///
    /// Torch/Pulsar load each plugin via <c>Assembly.Load(byte[])</c>, so
    /// every plugin sees a distinct CLR identity for custom types. The shared store
    /// therefore holds BCL types only: <see cref="SnapshotsKey"/> maps to
    /// <c>ConcurrentDictionary&lt;long, object[]&gt;</c> whose values are immutable <c>object[4]</c> packets:
    /// [0] <c>long[4]</c> { gridId, version, updatedUtcTicks, isProcessingData ? 1 : 0 };
    /// [1] <c>int[rooms * 5]</c> { RawRoomIndex, CellCount, SeedX, SeedY, SeedZ } per room;
    /// [2] <c>float[rooms * 2]</c> { OxygenLevel, EnvironmentOxygen } per room;
    /// [3] <c>byte[rooms]</c> { IsAirtight ? 1 : 0 } per room.
    /// </summary>
    public static class GridEnclosureBus
    {
        public const string AppDomainKey = "Rev.EngineCore.Enclosure.v1";
        public const int BusVersion = 1;

        public const string SnapshotsKey = "Snapshots";

        public const int PacketLength = 4;
        public const int PacketHeaderIndex = 0;
        public const int PacketIntsIndex = 1;
        public const int PacketFloatsIndex = 2;
        public const int PacketAirtightIndex = 3;
        public const int HeaderLength = 4;
        public const int IntsPerRoom = 5;
        public const int FloatsPerRoom = 2;

        private const string VersionKey = "Version";
        private const string CellSamplerKey = "CellSampler";
        private const string TopologyHandlersKey = "TopologyHandlers";
        private const string ServiceActiveKey = "ServiceActive";
        private const string TelemetryKey = "Telemetry";

        private const int TelemetrySnapshotBuilds = 0;
        private const int TelemetryChannelQueries = 1;
        private const int TelemetryChannelPushes = 2;
        private const int TelemetryPoolHits = 3;
        private const int TelemetryPoolMisses = 4;
        private const int TelemetrySlotCount = 5;

        public static bool IsServiceActive
        {
            get
            {
                var store = GetStoreOrNull();
                if (store == null || !store.TryGetValue(ServiceActiveKey, out var raw))
                {
                    return false;
                }

                return raw is bool && (bool)raw;
            }
        }

        public static void ResetForTests()
        {
            lock (string.Intern(AppDomainKey))
            {
                AppDomain.CurrentDomain.SetData(AppDomainKey, null);
            }
        }

        public static void SetServiceActive(bool active)
        {
            var store = GetOrCreateStore();
            store[ServiceActiveKey] = active;
        }

        public static bool PublishSnapshot(GridEnclosureSnapshot snapshot)
        {
            if (snapshot == null || snapshot.GridId == 0L)
            {
                return false;
            }

            var snapshots = GetSnapshotMap(GetOrCreateStore());
            if (snapshots == null)
            {
                return false;
            }

            snapshots[snapshot.GridId] = EncodePacket(snapshot);
            return true;
        }

        public static bool RemoveGrid(long gridId)
        {
            var store = GetStoreOrNull();
            if (store == null)
            {
                return false;
            }

            var snapshots = GetSnapshotMap(store);
            return snapshots != null && snapshots.TryRemove(gridId, out _);
        }

        public static bool TryGetSnapshot(long gridId, out GridEnclosureSnapshot snapshot)
        {
            snapshot = null;
            var store = GetStoreOrNull();
            if (store == null)
            {
                return false;
            }

            var snapshots = GetSnapshotMap(store);
            return snapshots != null
                && snapshots.TryGetValue(gridId, out var packet)
                && TryDecodePacket(gridId, packet, out snapshot);
        }

        /// <summary>
        /// Encodes a snapshot into the BCL-only <c>object[4]</c> wire packet stored under <see cref="SnapshotsKey"/>.
        /// </summary>
        private static object[] EncodePacket(GridEnclosureSnapshot snapshot)
        {
            GridEnclosureRoomRecord[] rooms = snapshot.Rooms;
            int count = rooms.Length;
            var header = new long[HeaderLength]
            {
                snapshot.GridId,
                snapshot.Version,
                snapshot.UpdatedUtcTicks,
                snapshot.IsProcessingData ? 1L : 0L
            };
            var ints = new int[count * IntsPerRoom];
            var floats = new float[count * FloatsPerRoom];
            var airtight = new byte[count];

            for (int i = 0; i < count; i++)
            {
                int ii = i * IntsPerRoom;
                ints[ii] = rooms[i].RawRoomIndex;
                ints[ii + 1] = rooms[i].CellCount;
                ints[ii + 2] = rooms[i].SeedX;
                ints[ii + 3] = rooms[i].SeedY;
                ints[ii + 4] = rooms[i].SeedZ;

                int fi = i * FloatsPerRoom;
                floats[fi] = rooms[i].OxygenLevel;
                floats[fi + 1] = rooms[i].EnvironmentOxygen;

                airtight[i] = rooms[i].IsAirtight ? (byte)1 : (byte)0;
            }

            return new object[PacketLength] { header, ints, floats, airtight };
        }

        private static bool TryDecodePacket(long gridId, object[] packet, out GridEnclosureSnapshot snapshot)
        {
            snapshot = null;
            if (packet == null || packet.Length != PacketLength)
            {
                return false;
            }

            var header = packet[PacketHeaderIndex] as long[];
            var ints = packet[PacketIntsIndex] as int[];
            var floats = packet[PacketFloatsIndex] as float[];
            var airtight = packet[PacketAirtightIndex] as byte[];
            if (header == null || header.Length != HeaderLength || header[0] != gridId
                || ints == null || floats == null || airtight == null)
            {
                return false;
            }

            int count = airtight.Length;
            if (ints.Length != count * IntsPerRoom || floats.Length != count * FloatsPerRoom)
            {
                return false;
            }

            GridEnclosureRoomRecord[] rooms = count > 0
                ? new GridEnclosureRoomRecord[count]
                : Array.Empty<GridEnclosureRoomRecord>();
            for (int i = 0; i < count; i++)
            {
                int ii = i * IntsPerRoom;
                int fi = i * FloatsPerRoom;
                rooms[i] = new GridEnclosureRoomRecord(
                    ints[ii],
                    airtight[i] != 0,
                    ints[ii + 1],
                    floats[fi],
                    floats[fi + 1],
                    ints[ii + 2],
                    ints[ii + 3],
                    ints[ii + 4]);
            }

            snapshot = new GridEnclosureSnapshot(header[0], header[1], header[2], header[3] != 0L, rooms);
            return true;
        }

        /// <summary>
        /// Registers the Layer-2 exterior sampler. The sampler receives (gridId, minXYZ, maxXYZ, long[12])
        /// and fills the buffer with the channel 49217 response layout. Passing null unregisters.
        /// </summary>
        public static bool RegisterCellSampler(Func<long, int, int, int, int, int, int, long[], bool> sampler)
        {
            if (sampler == null)
            {
                var existing = GetStoreOrNull();
                if (existing != null)
                {
                    existing.TryRemove(CellSamplerKey, out _);
                }

                return false;
            }

            var store = GetOrCreateStore();
            store[CellSamplerKey] = sampler;
            return true;
        }

        /// <summary>
        /// Invokes the registered Layer-2 sampler, which reads live <c>MyGridGasSystem</c> room state.
        /// SIM-THREAD ONLY: call from the game update thread. Off-thread consumers (BT-1, BT-5, BT-6
        /// background workers) must read the immutable <see cref="TryGetSnapshot"/> data instead.
        /// </summary>
        public static bool TrySampleExterior(
            long gridId,
            int minX,
            int minY,
            int minZ,
            int maxX,
            int maxY,
            int maxZ,
            long[] buffer)
        {
            if (buffer == null)
            {
                return false;
            }

            var store = GetStoreOrNull();
            if (store == null || !store.TryGetValue(CellSamplerKey, out var raw))
            {
                return false;
            }

            var sampler = raw as Func<long, int, int, int, int, int, int, long[], bool>;
            if (sampler == null)
            {
                return false;
            }

            try
            {
                return sampler(gridId, minX, minY, minZ, maxX, maxY, maxZ, buffer);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Subscribes to topology changes. Handlers are stored as a copy-on-write array so
        /// <see cref="NotifyTopologyChanged"/> is allocation-free and safe against (un)subscribe during dispatch.
        /// </summary>
        public static bool SubscribeTopologyChanged(Action<long, long> handler)
        {
            if (handler == null)
            {
                return false;
            }

            var store = GetOrCreateStore();
            lock (store)
            {
                var current = GetHandlers(store);
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler)
                    {
                        return false;
                    }
                }

                var next = new Action<long, long>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = handler;
                store[TopologyHandlersKey] = next;
                return true;
            }
        }

        public static bool UnsubscribeTopologyChanged(Action<long, long> handler)
        {
            if (handler == null)
            {
                return false;
            }

            var store = GetStoreOrNull();
            if (store == null)
            {
                return false;
            }

            lock (store)
            {
                var current = GetHandlers(store);
                int index = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    return false;
                }

                if (current.Length == 1)
                {
                    store.TryRemove(TopologyHandlersKey, out _);
                    return true;
                }

                var next = new Action<long, long>[current.Length - 1];
                if (index > 0)
                {
                    Array.Copy(current, 0, next, 0, index);
                }

                if (index < current.Length - 1)
                {
                    Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                }

                store[TopologyHandlersKey] = next;
                return true;
            }
        }

        /// <summary>
        /// Invokes every subscriber with (gridId, version). A throwing subscriber never blocks the rest.
        /// Returns the number of handlers that completed without throwing.
        /// </summary>
        public static int NotifyTopologyChanged(long gridId, long version)
        {
            var store = GetStoreOrNull();
            if (store == null)
            {
                return 0;
            }

            var handlers = GetHandlers(store);
            int delivered = 0;
            for (int i = 0; i < handlers.Length; i++)
            {
                try
                {
                    handlers[i](gridId, version);
                    delivered++;
                }
                catch
                {
                }
            }

            return delivered;
        }

        public static void RecordSnapshotBuild()
        {
            Increment(TelemetrySnapshotBuilds);
        }

        public static void RecordChannelQuery()
        {
            Increment(TelemetryChannelQueries);
        }

        public static void RecordChannelPush()
        {
            Increment(TelemetryChannelPushes);
        }

        public static void RecordPoolHit()
        {
            Increment(TelemetryPoolHits);
        }

        public static void RecordPoolMiss()
        {
            Increment(TelemetryPoolMisses);
        }

        public static GridEnclosureTelemetrySnapshot GetTelemetrySnapshot()
        {
            var store = GetStoreOrNull();
            var counters = store != null ? GetTelemetry(store) : null;
            if (counters == null)
            {
                return default(GridEnclosureTelemetrySnapshot);
            }

            return new GridEnclosureTelemetrySnapshot(
                Interlocked.Read(ref counters[TelemetrySnapshotBuilds]),
                Interlocked.Read(ref counters[TelemetryChannelQueries]),
                Interlocked.Read(ref counters[TelemetryChannelPushes]),
                Interlocked.Read(ref counters[TelemetryPoolHits]),
                Interlocked.Read(ref counters[TelemetryPoolMisses]));
        }

        private static void Increment(int slot)
        {
            var counters = GetTelemetry(GetOrCreateStore());
            if (counters != null)
            {
                Interlocked.Increment(ref counters[slot]);
            }
        }

        private static Action<long, long>[] GetHandlers(ConcurrentDictionary<string, object> store)
        {
            if (store.TryGetValue(TopologyHandlersKey, out var raw))
            {
                var handlers = raw as Action<long, long>[];
                if (handlers != null)
                {
                    return handlers;
                }
            }

            return Array.Empty<Action<long, long>>();
        }

        private static long[] GetTelemetry(ConcurrentDictionary<string, object> store)
        {
            return store.TryGetValue(TelemetryKey, out var raw) ? raw as long[] : null;
        }

        private static ConcurrentDictionary<long, object[]> GetSnapshotMap(
            ConcurrentDictionary<string, object> store)
        {
            return store.TryGetValue(SnapshotsKey, out var raw)
                ? raw as ConcurrentDictionary<long, object[]>
                : null;
        }

        private static ConcurrentDictionary<string, object> GetStoreOrNull()
        {
            return AppDomain.CurrentDomain.GetData(AppDomainKey) as ConcurrentDictionary<string, object>;
        }

        private static ConcurrentDictionary<string, object> GetOrCreateStore()
        {
            var existing = GetStoreOrNull();
            if (existing != null)
            {
                return existing;
            }

            lock (string.Intern(AppDomainKey))
            {
                existing = GetStoreOrNull();
                if (existing != null)
                {
                    return existing;
                }

                var created = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                created[VersionKey] = BusVersion;
                created[SnapshotsKey] = new ConcurrentDictionary<long, object[]>();
                created[TelemetryKey] = new long[TelemetrySlotCount];
                AppDomain.CurrentDomain.SetData(AppDomainKey, created);
                return created;
            }
        }
    }

    /// <summary>
    /// Thread-safe bounded pool of <see cref="HashSet{T}"/> scratch sets. Sets that grew beyond
    /// <see cref="MaxRetainedCount"/> items are dropped on return so one huge room never pins memory.
    /// Hits and misses are also reported to <see cref="GridEnclosureBus"/> telemetry.
    ///
    /// Staged infrastructure: currently unwired; it is consumed once the IL-transpiler slice replaces
    /// the gas system's per-rebuild set allocations. Callers must NOT call <c>Clear()</c> before
    /// <see cref="Return"/>: the pool needs the populated <c>Count</c> to evict oversized buckets,
    /// and it clears retained sets itself.
    /// </summary>
    public sealed class GridEnclosureHashSetPool<T>
    {
        public const int DefaultMaxPooled = 16;
        public const int DefaultMaxRetainedCount = 4096;

        private readonly object _lock = new object();
        private readonly Stack<HashSet<T>> _pool;
        private readonly IEqualityComparer<T> _comparer;
        private long _hits;
        private long _misses;
        private long _evictions;

        public GridEnclosureHashSetPool()
            : this(DefaultMaxPooled, DefaultMaxRetainedCount, null)
        {
        }

        public GridEnclosureHashSetPool(int maxPooled, int maxRetainedCount, IEqualityComparer<T> comparer)
        {
            MaxPooled = maxPooled < 1 ? 1 : maxPooled;
            MaxRetainedCount = maxRetainedCount < 0 ? 0 : maxRetainedCount;
            _comparer = comparer ?? EqualityComparer<T>.Default;
            _pool = new Stack<HashSet<T>>(MaxPooled);
        }

        public int MaxPooled { get; }

        public int MaxRetainedCount { get; }

        public long PoolHits
        {
            get { return Interlocked.Read(ref _hits); }
        }

        public long PoolMisses
        {
            get { return Interlocked.Read(ref _misses); }
        }

        public long PoolEvictions
        {
            get { return Interlocked.Read(ref _evictions); }
        }

        public int PooledCount
        {
            get
            {
                lock (_lock)
                {
                    return _pool.Count;
                }
            }
        }

        public HashSet<T> Rent()
        {
            HashSet<T> set = null;
            lock (_lock)
            {
                if (_pool.Count > 0)
                {
                    set = _pool.Pop();
                }
            }

            if (set != null)
            {
                Interlocked.Increment(ref _hits);
                GridEnclosureBus.RecordPoolHit();
                return set;
            }

            Interlocked.Increment(ref _misses);
            GridEnclosureBus.RecordPoolMiss();
            return new HashSet<T>(_comparer);
        }

        /// <summary>
        /// Returns a set to the pool. Returns true when retained; false when null, foreign-comparer,
        /// already pooled, oversized (evicted), or the pool is full (evicted).
        /// </summary>
        public bool Return(HashSet<T> set)
        {
            if (set == null || !Equals(set.Comparer, _comparer))
            {
                return false;
            }

            if (set.Count > MaxRetainedCount)
            {
                Interlocked.Increment(ref _evictions);
                return false;
            }

            set.Clear();
            lock (_lock)
            {
                if (_pool.Contains(set))
                {
                    return false;
                }

                if (_pool.Count >= MaxPooled)
                {
                    Interlocked.Increment(ref _evictions);
                    return false;
                }

                _pool.Push(set);
                return true;
            }
        }
    }
}
