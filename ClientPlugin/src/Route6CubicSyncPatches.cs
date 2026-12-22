using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Revale.Core.Layer2;
using Rev.EngineCore;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication.History;
using Sandbox.Game.World;
using VRage;
using VRage.Game.Entity;
using VRage.Library.Utils;
using VRage.Network;
using VRageMath;

namespace Revale.Core.Pulsar
{
    /// <summary>
    /// Route 6B client helper: cubic Hermite position sampling for remote animated grids and an adaptive
    /// playout delay fed from server-timestamp arrival jitter.
    ///
    /// SE 1.211 decompile facts this file relies on (verified):
    ///  - MyAnimatedSnapshotSync.Update calls m_history.Get exactly once (call site is unique) with
    ///    myTimeSpan = clientTimestamp - TimeShift, then PruneTooOld(myTimeSpan).
    ///  - MySnapshotHistory.PruneTooOld keeps 5000 ms of history (+2 samples), so even though Read's prune
    ///    uses the vanilla 64 ms shift (a newer cutoff by delta than Update's 64+delta playout cutoff),
    ///    the 5000 ms retention window still leaves ample headroom above MaxDelayMs (160 ms). Update's two
    ///    TimeShift loads (shift + debug draw) are replaced together so Get and PruneTooOld share one shift.
    ///  - For ParentId == 0, MySnapshot.Position is world-space CoM (Pivot = CenterOfMassLocal transformed) and
    ///    LinearVelocity is Physics.LinearVelocity (world CoM derivative). Cubic is applied only when both
    ///    bracketing samples have a stable Pivot.
    ///  - MyReplicationClient.m_lastStateSyncPacketId advances ONLY on non-streaming, non-duplicate state-sync
    ///    packets. Prefix/Postfix pair compares m_lastStateSyncPacketId and reads m_lastServerTimestamp /
    ///    m_lastServerTimeStampReceivedTime without touching packet.BitStream.
    /// </summary>
    public static class Route6CubicSyncPatches
    {
        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const float MaxPivotDriftSq = 0.0025f; // 5 cm

        private static readonly object PlayoutLock = new object();
        private static readonly Route6PlayoutDelayEstimator PlayoutEstimator = new Route6PlayoutDelayEstimator();

        private static readonly MethodInfo s_animatedUpdate = Safe(() => typeof(MyAnimatedSnapshotSync).GetMethod(
            "Update", BindingFlags.Instance | BindingFlags.Public, null,
            new[] { typeof(MyTimeSpan), typeof(MySnapshotSyncSetup) }, null));

        private static readonly MethodInfo s_historyGet = Safe(() => typeof(MySnapshotHistory).GetMethod(
            "Get", BindingFlags.Instance | BindingFlags.Public, null,
            new[] { typeof(MyTimeSpan), typeof(MySnapshotHistory.MyItem).MakeByRefType() }, null));

        private static readonly MethodInfo s_sampleHistory = typeof(Route6CubicSyncPatches).GetMethod(
            nameof(SampleHistory), BindingFlags.Public | BindingFlags.Static);

        private static readonly MethodInfo s_onServerStateSync = Safe(() => typeof(MyReplicationClient).GetMethod(
            "OnServerStateSync", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(MyPacket) }, null));

        private static readonly MethodInfo s_onServerStateSyncPrefix = typeof(Route6CubicSyncPatches).GetMethod(
            nameof(OnServerStateSyncPrefix), BindingFlags.Public | BindingFlags.Static);

        private static readonly MethodInfo s_onServerStateSyncPostfix = typeof(Route6CubicSyncPatches).GetMethod(
            nameof(OnServerStateSyncPostfix), BindingFlags.Public | BindingFlags.Static);

        private static readonly FieldInfo s_timeShiftField = Safe(() => typeof(MyAnimatedSnapshotSync).GetField(
            "TimeShift", BindingFlags.Static | BindingFlags.Public));

        private static readonly MethodInfo s_effectiveTimeShift = typeof(Route6CubicSyncPatches).GetMethod(
            nameof(GetEffectiveTimeShift), BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(MyTimeSpan) }, null);

        private static Action<string> s_logWarn;
        private static volatile CubicAccessors s_cubicAccessors;
        private static volatile PlayoutAccessors s_playoutAccessors;
        private static int s_cubicFaulted;
        private static int s_playoutFaulted;
        private static long s_playoutDeltaTicks;
        private static long s_lastServerTicks = long.MinValue;
        private static long s_lastClientTimestampTicks = long.MinValue;
        private static WeakReference s_lastClientRef;

        public static MethodInfo AnimatedUpdateTarget => s_animatedUpdate;
        public static MethodInfo HistoryGetTarget => s_historyGet;
        public static MethodInfo SampleHistoryReplacement => s_sampleHistory;
        public static MethodInfo OnServerStateSyncTarget => s_onServerStateSync;
        public static MethodInfo OnServerStateSyncPrefixMethod => s_onServerStateSyncPrefix;
        public static MethodInfo OnServerStateSyncPostfixMethod => s_onServerStateSyncPostfix;
        public static FieldInfo TimeShiftField => s_timeShiftField;
        public static MethodInfo EffectiveTimeShiftReplacement => s_effectiveTimeShift;

        public static void SetLogger(Action<string> logWarn)
        {
            s_logWarn = logWarn;
        }

        /// <summary>Verifies and compiles ONLY the Cubic Hermite targets/accessors (isolated from playout).</summary>
        public static bool ProbeCubicTargets(out string missingSummary)
        {
            var missing = new List<string>();
            if (s_animatedUpdate == null)
                missing.Add("MyAnimatedSnapshotSync.Update(MyTimeSpan,MySnapshotSyncSetup)");
            if (s_historyGet == null)
                missing.Add("MySnapshotHistory.Get(MyTimeSpan,out MyItem)");
            if (s_sampleHistory == null)
                missing.Add("Route6CubicSyncPatches.SampleHistory");

            CubicAccessors accessors = BuildCubicAccessors(missing);
            s_cubicAccessors = missing.Count == 0 ? accessors : null;
            missingSummary = string.Join(", ", missing.ToArray());
            return missing.Count == 0;
        }

        /// <summary>Verifies and compiles ONLY the Adaptive Playout targets/accessors (isolated from cubic).</summary>
        public static bool ProbePlayoutTargets(out string missingSummary)
        {
            var missing = new List<string>();
            if (s_animatedUpdate == null)
                missing.Add("MyAnimatedSnapshotSync.Update(MyTimeSpan,MySnapshotSyncSetup)");
            if (s_onServerStateSync == null)
                missing.Add("MyReplicationClient.OnServerStateSync(MyPacket)");
            if (s_onServerStateSyncPrefix == null)
                missing.Add("Route6CubicSyncPatches.OnServerStateSyncPrefix");
            if (s_onServerStateSyncPostfix == null)
                missing.Add("Route6CubicSyncPatches.OnServerStateSyncPostfix");
            if (s_timeShiftField == null || s_timeShiftField.FieldType != typeof(MyTimeSpan))
                missing.Add("MyAnimatedSnapshotSync.TimeShift");
            if (s_effectiveTimeShift == null)
                missing.Add("Route6CubicSyncPatches.GetEffectiveTimeShift");

            PlayoutAccessors accessors = BuildPlayoutAccessors(missing);
            s_playoutAccessors = missing.Count == 0 ? accessors : null;
            missingSummary = string.Join(", ", missing.ToArray());
            return missing.Count == 0;
        }

        /// <summary>Verifies every reflected member for both Route 6B features offline.</summary>
        public static bool ProbeTargets(out string missingSummary)
        {
            bool cubicOk = ProbeCubicTargets(out string m1);
            bool playoutOk = ProbePlayoutTargets(out string m2);
            if (cubicOk && playoutOk)
            {
                missingSummary = string.Empty;
                return true;
            }
            missingSummary = string.IsNullOrEmpty(m1) ? m2 : (string.IsNullOrEmpty(m2) ? m1 : (m1 + ", " + m2));
            return false;
        }

        public static void ResetSessionState()
        {
            lock (PlayoutLock)
            {
                PlayoutEstimator.Reset();
                Interlocked.Exchange(ref s_playoutDeltaTicks, 0L);
                Interlocked.Exchange(ref s_lastServerTicks, long.MinValue);
                Interlocked.Exchange(ref s_lastClientTimestampTicks, long.MinValue);
                s_lastClientRef = null;
            }

            Route6TelemetryBus.SetPlayoutDelayGauge(Route6PlayoutDelayEstimator.BaseDelayMs);
            Interlocked.Exchange(ref s_cubicFaulted, 0);
            Interlocked.Exchange(ref s_playoutFaulted, 0);
        }

        /// <summary>
        /// Replacement for MyAnimatedSnapshotSync.Update's TimeShift loads. Steps the applied delay
        /// strictly against the actual advance of Update's clientTimestamp (MyReplicationClient.Timestamp),
        /// bounded to &lt;= 25% of that advance. When LastServerTime holds or slows clientTimestamp during
        /// a packet stall—or across multiple grids updated on the same tick—advanceMs is 0 and applied
        /// delay never increases, guaranteeing strictly monotonic playout without rewind.
        /// </summary>
        public static MyTimeSpan GetEffectiveTimeShift(MyTimeSpan clientTimestamp)
        {
            MyTimeSpan vanilla = MyAnimatedSnapshotSync.TimeShift;
            if (!Route6TelemetryBus.IsAdaptivePlayoutEnabled || !Route6TelemetryBus.IsPlayoutPatchActive
                || Volatile.Read(ref s_playoutFaulted) != 0)
                return vanilla;

            long ticks = clientTimestamp.Ticks;
            if (ticks > 0L)
            {
                long prev = Interlocked.Read(ref s_lastClientTimestampTicks);
                if (ticks != prev)
                {
                    lock (PlayoutLock)
                    {
                        long lockedPrev = s_lastClientTimestampTicks;
                        if (lockedPrev == long.MinValue)
                        {
                            Interlocked.Exchange(ref s_lastClientTimestampTicks, ticks);
                        }
                        else if (ticks > lockedPrev)
                        {
                            double advanceMs = Math.Min(100.0, MyTimeSpan.FromTicks(ticks - lockedPrev).Milliseconds);
                            Interlocked.Exchange(ref s_lastClientTimestampTicks, ticks);
                            if (advanceMs > 0.0)
                            {
                                double applied = PlayoutEstimator.StepAppliedDelay(advanceMs);
                                Interlocked.Exchange(ref s_playoutDeltaTicks,
                                    MyTimeSpan.FromMilliseconds(applied - Route6PlayoutDelayEstimator.BaseDelayMs).Ticks);
                                Route6TelemetryBus.SetPlayoutDelayGauge(applied);
                            }
                        }
                        else if (ticks < lockedPrev)
                        {
                            // Clock moved backward (e.g. session reload or client timestamp reset): re-anchor without stepping.
                            Interlocked.Exchange(ref s_lastClientTimestampTicks, ticks);
                        }
                    }
                }
            }

            return vanilla + MyTimeSpan.FromTicks(Interlocked.Read(ref s_playoutDeltaTicks));
        }

        /// <summary>
        /// Replacement for MySnapshotHistory.Get inside MyAnimatedSnapshotSync.Update. targetTimestamp already
        /// carries the effective (adaptive) playout shift when the playout transpiler is active.
        /// </summary>
        public static void SampleHistory(MySnapshotHistory history, MyTimeSpan targetTimestamp,
            out MySnapshotHistory.MyItem item, MyAnimatedSnapshotSync sync)
        {
            history.Get(targetTimestamp, out item);

            if (!Route6TelemetryBus.IsCubicPatchActive || !Route6TelemetryBus.IsCubicSyncEnabled
                || Volatile.Read(ref s_cubicFaulted) != 0
                || !item.Valid || item.Type != MySnapshotHistory.SnapshotType.Interpolation
                || !item.Snapshot.Active || item.Snapshot.ParentId != 0L)
                return;

            try
            {
                CubicAccessors accessors = s_cubicAccessors;
                if (accessors == null || accessors.GetHistoryList == null || !IsEligibleRemoteGrid(accessors, sync))
                {
                    Route6TelemetryBus.RecordCubicDecision(false, Route6CubicRejectReason.None);
                    return;
                }

                List<MySnapshotHistory.MyItem> list = accessors.GetHistoryList(history);
                if (list == null || !TryFindBracket(list, targetTimestamp, out MySnapshotHistory.MyItem a,
                        out MySnapshotHistory.MyItem b))
                {
                    Route6TelemetryBus.RecordCubicDecision(false, Route6CubicRejectReason.None);
                    return;
                }

                if (!a.Valid || !b.Valid || !a.Snapshot.Active || !b.Snapshot.Active
                    || a.Snapshot.ParentId != 0L || b.Snapshot.ParentId != 0L
                    || a.Snapshot.InheritRotation != b.Snapshot.InheritRotation
                    || Vector3.DistanceSquared(a.Snapshot.Pivot, b.Snapshot.Pivot) > MaxPivotDriftSq)
                {
                    Route6TelemetryBus.RecordCubicDecision(false, Route6CubicRejectReason.None);
                    return;
                }

                double dt = (b.Timestamp - a.Timestamp).Seconds;
                if (!(dt > 0.0))
                {
                    Route6TelemetryBus.RecordCubicDecision(false, Route6CubicRejectReason.OutOfRangeDt);
                    return;
                }

                double t = (targetTimestamp - a.Timestamp).Seconds / dt;
                Vector3D p0 = a.Snapshot.Position;
                Vector3D p1 = b.Snapshot.Position;
                Vector3 v0 = a.Snapshot.LinearVelocity;
                Vector3 v1 = b.Snapshot.LinearVelocity;
                if (Route6CubicHermiteCore.TryEvaluateCubicPosition(
                        p0.X, p0.Y, p0.Z, v0.X, v0.Y, v0.Z,
                        p1.X, p1.Y, p1.Z, v1.X, v1.Y, v1.Z,
                        dt, t, out double rx, out double ry, out double rz, out Route6CubicRejectReason reason))
                {
                    item.Snapshot.Position = new Vector3D(rx, ry, rz);
                    Route6TelemetryBus.RecordCubicDecision(true, Route6CubicRejectReason.None);
                }
                else
                {
                    Route6TelemetryBus.RecordCubicDecision(false, reason);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref s_cubicFaulted, 1) == 0)
                    Route6ServerPriorityPatches.Warn(s_logWarn, "Route 6B cubic sync disabled after fault: " + ex.Message);
                history.Get(targetTimestamp, out item);
            }
        }

        /// <summary>Harmony prefix: captures previous non-streaming packet id to exclude streaming/duplicate packets.</summary>
        public static void OnServerStateSyncPrefix(MyReplicationClient __instance, out byte __state)
        {
            __state = 0;
            if (!Route6TelemetryBus.IsAdaptivePlayoutEnabled || !Route6TelemetryBus.IsPlayoutPatchActive
                || Volatile.Read(ref s_playoutFaulted) != 0 || __instance == null)
                return;

            try
            {
                PlayoutAccessors accessors = s_playoutAccessors;
                if (accessors != null && accessors.GetLastStateSyncPacketId != null)
                    __state = accessors.GetLastStateSyncPacketId(__instance);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref s_playoutFaulted, 1) == 0)
                    Route6ServerPriorityPatches.Warn(s_logWarn, "Route 6B adaptive playout disabled after prefix fault: " + ex.Message);
                Interlocked.Exchange(ref s_playoutDeltaTicks, 0L);
                Route6TelemetryBus.SetPlayoutDelayGauge(Route6PlayoutDelayEstimator.BaseDelayMs);
            }
        }

        /// <summary>
        /// Harmony postfix: feeds the playout estimator only on non-streaming, non-duplicate state-sync packets
        /// scoped to the active MyReplicationClient instance. Never reads packet.BitStream.
        /// </summary>
        public static void OnServerStateSyncPostfix(MyReplicationClient __instance, byte __state)
        {
            if (!Route6TelemetryBus.IsAdaptivePlayoutEnabled || !Route6TelemetryBus.IsPlayoutPatchActive
                || Volatile.Read(ref s_playoutFaulted) != 0 || __instance == null)
                return;

            try
            {
                PlayoutAccessors accessors = s_playoutAccessors;
                if (accessors == null || accessors.GetLastStateSyncPacketId == null
                    || accessors.GetLastServerTimestamp == null || accessors.GetLastServerReceivedTime == null)
                    return;

                // Only ordinary non-streaming, non-duplicate packets advance m_lastStateSyncPacketId.
                if (accessors.GetLastStateSyncPacketId(__instance) == __state)
                    return;

                MyTimeSpan serverTime = accessors.GetLastServerTimestamp(__instance);
                MyTimeSpan receiveTime = accessors.GetLastServerReceivedTime(__instance);
                if (serverTime.Ticks <= 0L || receiveTime.Ticks <= 0L)
                    return;

                double applied;
                lock (PlayoutLock)
                {
                    object lastClient = s_lastClientRef != null ? s_lastClientRef.Target : null;
                    if (!ReferenceEquals(lastClient, __instance))
                    {
                        s_lastClientRef = new WeakReference(__instance);
                        PlayoutEstimator.Reset();
                        Interlocked.Exchange(ref s_playoutDeltaTicks, 0L);
                        s_lastServerTicks = long.MinValue;
                        Interlocked.Exchange(ref s_lastClientTimestampTicks, long.MinValue);
                    }

                    long last = s_lastServerTicks;
                    if (serverTime.Ticks <= last)
                        return; // no advancing sample (older/out-of-order or already sampled)

                    s_lastServerTicks = serverTime.Ticks;
                    PlayoutEstimator.RecordSample(receiveTime.Milliseconds, serverTime.Milliseconds);
                    applied = PlayoutEstimator.CurrentDelayMs;
                }

                Route6TelemetryBus.RecordPlayoutDelay(applied);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref s_playoutFaulted, 1) == 0)
                    Route6ServerPriorityPatches.Warn(s_logWarn, "Route 6B adaptive playout disabled after fault: " + ex.Message);
                Interlocked.Exchange(ref s_playoutDeltaTicks, 0L);
                Route6TelemetryBus.SetPlayoutDelayGauge(Route6PlayoutDelayEstimator.BaseDelayMs);
            }
        }

        private static bool IsEligibleRemoteGrid(CubicAccessors accessors, MyAnimatedSnapshotSync sync)
        {
            if (sync == null || accessors.GetEntity == null)
                return false;
            MyCubeGrid grid = accessors.GetEntity(sync) as MyCubeGrid;
            if (grid == null || grid.Closed || grid.MarkedForClose || grid.IsStatic
                || grid.Physics == null || grid.Parent != null)
                return false;
            MySession session = MySession.Static;
            return session == null || !ReferenceEquals(session.TopMostControlledEntity, grid);
        }

        /// <summary>
        /// Binary search over the time-ordered history for a, b with a.Timestamp &lt; t &lt; b.Timestamp
        /// (same split vanilla Get uses: first index whose timestamp >= t).
        /// </summary>
        private static bool TryFindBracket(List<MySnapshotHistory.MyItem> list, MyTimeSpan t,
            out MySnapshotHistory.MyItem a, out MySnapshotHistory.MyItem b)
        {
            a = default(MySnapshotHistory.MyItem);
            b = default(MySnapshotHistory.MyItem);
            int lo = 0;
            int hi = list.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (t > list[mid].Timestamp)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            if (lo <= 0 || lo >= list.Count)
                return false;
            a = list[lo - 1];
            b = list[lo];
            return a.Timestamp < t && t < b.Timestamp;
        }

        private static CubicAccessors BuildCubicAccessors(List<string> missing)
        {
            var accessors = new CubicAccessors();
            try
            {
                FieldInfo entityField = typeof(MyAnimatedSnapshotSync).GetField("m_entity", InstanceAny);
                if (entityField != null && typeof(MyEntity).IsAssignableFrom(entityField.FieldType))
                {
                    ParameterExpression p = Expression.Parameter(typeof(MyAnimatedSnapshotSync), "sync");
                    accessors.GetEntity = Expression.Lambda<Func<MyAnimatedSnapshotSync, MyEntity>>(
                        Expression.Convert(Expression.Field(p, entityField), typeof(MyEntity)), p).Compile();
                }
                else
                {
                    missing.Add("MyAnimatedSnapshotSync.m_entity");
                }
            }
            catch (Exception)
            {
                missing.Add("MyAnimatedSnapshotSync.m_entity accessor");
            }

            try
            {
                FieldInfo listField = typeof(MySnapshotHistory).GetField("m_history", InstanceAny);
                if (listField != null && listField.FieldType == typeof(List<MySnapshotHistory.MyItem>))
                {
                    ParameterExpression p = Expression.Parameter(typeof(MySnapshotHistory), "history");
                    accessors.GetHistoryList = Expression.Lambda<Func<MySnapshotHistory, List<MySnapshotHistory.MyItem>>>(
                        Expression.Field(p, listField), p).Compile();
                }
                else
                {
                    missing.Add("MySnapshotHistory.m_history");
                }
            }
            catch (Exception)
            {
                missing.Add("MySnapshotHistory.m_history accessor");
            }

            return accessors;
        }

        private static PlayoutAccessors BuildPlayoutAccessors(List<string> missing)
        {
            var accessors = new PlayoutAccessors
            {
                GetLastServerTimestamp = BuildClientFieldAccessor<MyTimeSpan>("m_lastServerTimestamp", missing),
                GetLastServerReceivedTime = BuildClientFieldAccessor<MyTimeSpan>("m_lastServerTimeStampReceivedTime", missing),
                GetLastStateSyncPacketId = BuildClientFieldAccessor<byte>("m_lastStateSyncPacketId", missing),
            };
            return accessors;
        }

        private static Func<MyReplicationClient, TField> BuildClientFieldAccessor<TField>(string fieldName, List<string> missing)
        {
            try
            {
                FieldInfo field = typeof(MyReplicationClient).GetField(fieldName, InstanceAny);
                if (field == null || field.FieldType != typeof(TField))
                {
                    missing.Add("MyReplicationClient." + fieldName);
                    return null;
                }

                ParameterExpression p = Expression.Parameter(typeof(MyReplicationClient), "client");
                return Expression.Lambda<Func<MyReplicationClient, TField>>(Expression.Field(p, field), p).Compile();
            }
            catch (Exception)
            {
                missing.Add("MyReplicationClient." + fieldName + " accessor");
                return null;
            }
        }

        private static T Safe<T>(Func<T> lookup) where T : class
        {
            try
            {
                return lookup();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class CubicAccessors
        {
            public Func<MyAnimatedSnapshotSync, MyEntity> GetEntity;
            public Func<MySnapshotHistory, List<MySnapshotHistory.MyItem>> GetHistoryList;
        }

        private sealed class PlayoutAccessors
        {
            public Func<MyReplicationClient, MyTimeSpan> GetLastServerTimestamp;
            public Func<MyReplicationClient, MyTimeSpan> GetLastServerReceivedTime;
            public Func<MyReplicationClient, byte> GetLastStateSyncPacketId;
        }
    }
}
