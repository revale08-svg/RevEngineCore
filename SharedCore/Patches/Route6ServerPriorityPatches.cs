using System;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Rev.EngineCore;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.World;
using VRage.Library.Utils;
using VRage.Network;
using VRage.Utils;
using VRageMath;

namespace Revale.Core.Layer2
{
    public static class Route6ServerPriorityPatches
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding;
        private static readonly Type ClientType = typeof(MyReplicationServer).Assembly.GetType("VRage.Network.MyClient");
        private static readonly Lazy<Accessors> MemberAccess = new Lazy<Accessors>(() => new Accessors());
        private static int _faulted;

        public static MethodInfo ScheduleStateGroupSyncTarget { get; } = ClientType == null ? null
            : typeof(MyReplicationServer).GetMethod("ScheduleStateGroupSync", InstanceMembers, null,
                new[] { ClientType, typeof(MyStateDataEntry), typeof(long), typeof(bool) }, null);

        public static MethodInfo RandomNextIntIntTarget { get; } = typeof(MyRandom).GetMethod(nameof(MyRandom.Next),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding, null,
            new[] { typeof(int), typeof(int) }, null);

        public static MethodInfo NextAdjustedIntervalReplacement { get; } = typeof(Route6ServerPriorityPatches).GetMethod(
            nameof(NextAdjustedInterval), BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding,
            null, new[] { typeof(MyRandom), typeof(int), typeof(int), typeof(object), typeof(object) }, null);

        public static bool ProbeTargets(out string missingSummary)
        {
            if (ScheduleStateGroupSyncTarget?.ReturnType != typeof(void))
            {
                missingSummary = "MyReplicationServer.ScheduleStateGroupSync(MyClient, MyStateDataEntry, long, bool)";
                return false;
            }
            if (RandomNextIntIntTarget?.ReturnType != typeof(int) || NextAdjustedIntervalReplacement?.ReturnType != typeof(int))
            {
                missingSummary = "MyRandom.Next(int, int) or Route6ServerPriorityPatches.NextAdjustedInterval";
                return false;
            }
            try
            {
                // Force expression compilation before the transpiler is installed.
                _ = MemberAccess.Value;
                missingSummary = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                missingSummary = "Route 6 server accessors: " + ex.Message;
                return false;
            }
        }

        public static int NextAdjustedInterval(MyRandom random, int minValue, int maxValue, object client, object groupEntry)
        {
            if (random == null)
                return minValue;
            if (minValue != 1 || maxValue <= 2 || Volatile.Read(ref _faulted) != 0 || !Route6TelemetryBus.IsServerPriorityEnabled)
                return random.Next(minValue, maxValue);

            try
            {
                maxValue = GetAdjustedMaximum(maxValue, client, groupEntry);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _faulted, 1) == 0)
                    Warn(null, "[ROUTE6 DBG-05] Server priority faulted; using vanilla replication intervals: " + ex.Message);
            }

            // The original RNG is called once. An engine RNG exception is not a policy fault.
            return random.Next(minValue, maxValue);
        }

        public static bool IsFaulted => Volatile.Read(ref _faulted) != 0;
        public static void ResetSessionState() => Interlocked.Exchange(ref _faulted, 0);
        public static void ResetPatchState() => ReportServerPatched(false);
        public static void ReportServerPatched(bool active) => Route6TelemetryBus.SetServerPatchActive(active);

        public static string FormatTelemetrySummary()
        {
            var s = Route6TelemetryBus.GetSnapshot();
            return string.Format(CultureInfo.InvariantCulture,
                "[ROUTE6 DBG-05] server={0} evaluated={1} boosted={2} throttled={3} unchanged={4} linkedBypass={5} controlledBypass={6}",
                !s.ServerPatchActive ? "inactive" : Volatile.Read(ref _faulted) != 0 ? "faulted"
                    : s.ServerPriorityEnabled ? "enabled" : "disabled",
                s.ServerEvaluated, s.ServerBoosted, s.ServerThrottled, s.ServerUnchanged,
                s.ServerLinkedBypassed, s.ServerControlledBypassed);
        }

        public static void Warn(Action<string> logWarn, string message)
        {
            try
            {
                if (logWarn != null)
                    logWarn(message);
                else
                    MyLog.Default?.WriteLine(message);
            }
            catch (Exception) { /* Logging must not prevent vanilla fallback. */ }
        }

        private static int GetAdjustedMaximum(int maxValue, object client, object groupEntry)
        {
            if (client == null || groupEntry == null)
                return maxValue;
            var accessors = MemberAccess.Value;
            if (!(accessors.Group(groupEntry) is MyEntityPhysicsStateGroupBase group))
                return maxValue;

            var owner = accessors.Owner(groupEntry);
            var state = accessors.State(client);
            if (owner == null || state == null)
                return maxValue;
            var parent = owner.GetParent();
            var replicable = parent ?? owner;
            if (replicable == accessors.ControlledReplicable(state) || replicable == accessors.CharacterReplicable(state))
            {
                Route6TelemetryBus.RecordServerDecision(Route6IntervalAction.Unchanged, false, true);
                return maxValue;
            }

            if (!(group.Entity is MyCubeGrid grid) || !grid.InScene || grid.Closed || grid.MarkedForClose || grid.IsStatic)
                return maxValue;

            // Bypass grids actively controlled by this client (including Remote Control drones > 2 km from seated body).
            MyPlayer controlling = Sync.Players?.GetControllingPlayer(grid);
            if (controlling != null && controlling.Id.SteamId == state.EndpointId.Id.Value)
            {
                Route6TelemetryBus.RecordServerDecision(Route6IntervalAction.Unchanged, false, true);
                return maxValue;
            }

            var physics = grid.Physics;
            if (physics == null)
                return maxValue;

            // Quick parent checks first (no dictionary lookup).
            if (grid.Parent != null || parent != null)
            {
                Route6TelemetryBus.RecordServerDecision(Route6IntervalAction.Unchanged, true, false);
                return maxValue;
            }

            // Prefer active Position (remote control drone / remote camera / cockpit / spectator); if both
            // Position and CharacterRealPosition exist, use whichever is closer to the grid so neither view
            // nor seated body surroundings get throttled or lose high-speed closing boosts.
            Vector3D gridPos = grid.PositionComp.GetPosition();
            Vector3D? activePos = accessors.Position(state);
            Vector3D? bodyPos = accessors.CharacterRealPosition(state);
            Vector3D observer;
            if (activePos.HasValue && bodyPos.HasValue)
            {
                double dActiveSq = Vector3D.DistanceSquared(activePos.Value, gridPos);
                double dBodySq = Vector3D.DistanceSquared(bodyPos.Value, gridPos);
                observer = dActiveSq <= dBodySq ? activePos.Value : bodyPos.Value;
            }
            else if (activePos.HasValue)
            {
                observer = activePos.Value;
            }
            else if (bodyPos.HasValue)
            {
                observer = bodyPos.Value;
            }
            else
            {
                Route6TelemetryBus.RecordServerDecision(Route6IntervalAction.Unchanged, false, false);
                return maxValue;
            }

            Vector3D toObserver = observer - gridPos;
            double distance = toObserver.Length();
            var velocity = physics.LinearVelocity;
            double closing = distance > 0.0 ? Vector3D.Dot(toObserver, velocity) / distance : 0.0;
            int adjusted = Route6ReplicationPolicy.ComputeAdjustedInterval(Math.Max(1, maxValue / 2), false, false, true,
                distance, velocity.Length(), closing, physics.LinearAcceleration.Length(), out Route6IntervalAction action);

            // Only query MyCubeGridGroups when the policy would actually alter cadence, keeping all
            // physically/logically linked grids strictly on vanilla intervals while avoiding hot-path lookups.
            if (action != Route6IntervalAction.Unchanged)
            {
                var groups = MyCubeGridGroups.Static;
                if (groups == null || IsPhysicallyOrLogicallyMultiGrid(groups, grid))
                {
                    Route6TelemetryBus.RecordServerDecision(Route6IntervalAction.Unchanged, groups != null, false);
                    return maxValue;
                }
            }

            Route6TelemetryBus.RecordServerDecision(action, false, false);

            // Keep Keen's [1, 2*interval) jitter. The 60-tick cap is nominal (max draw 119 ticks).
            return action == Route6IntervalAction.Unchanged ? maxValue : Math.Max(2, adjusted * 2);
        }

        private static bool IsPhysicallyOrLogicallyMultiGrid(MyCubeGridGroups groups, MyCubeGrid grid)
            => groups != null && (groups.Physical.GetGroup(grid)?.Nodes.Count > 1 || groups.Logical.GetGroup(grid)?.Nodes.Count > 1);

        private static Func<object, T> CompileGetter<T>(Type type, string name)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var typed = Expression.Convert(instance, type);
            var member = type.GetField(name, InstanceMembers) as MemberInfo ?? type.GetProperty(name, InstanceMembers);
            if (member == null)
                throw new MissingMemberException(type.FullName, name);
            var body = Expression.MakeMemberAccess(typed, member);
            if (body.Type != typeof(T))
                throw new InvalidOperationException(type.FullName + "." + name + " has unexpected type " + body.Type.FullName);
            return Expression.Lambda<Func<object, T>>(body, instance).Compile();
        }

        private sealed class Accessors
        {
            internal readonly Func<object, MyClientStateBase> State = CompileGetter<MyClientStateBase>(ClientType, "State");
            internal readonly Func<object, IMyStateGroup> Group = CompileGetter<IMyStateGroup>(typeof(MyStateDataEntry), "Group");
            internal readonly Func<object, IMyReplicable> Owner = CompileGetter<IMyReplicable>(typeof(MyStateDataEntry), "Owner");
            internal readonly Func<object, Vector3D?> CharacterRealPosition = CompileGetter<Vector3D?>(typeof(MyClientStateBase), "CharacterRealPosition");
            internal readonly Func<object, Vector3D?> Position = CompileGetter<Vector3D?>(typeof(MyClientStateBase), "Position");
            internal readonly Func<object, IMyReplicable> ControlledReplicable = CompileGetter<IMyReplicable>(typeof(MyClientStateBase), "ControlledReplicable");
            internal readonly Func<object, IMyReplicable> CharacterReplicable = CompileGetter<IMyReplicable>(typeof(MyClientStateBase), "CharacterReplicable");
        }
    }
}
