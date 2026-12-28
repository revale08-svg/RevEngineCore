using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading;
using Rev.EngineCore;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using VRage.ModAPI;
using VRageMath;

namespace Revale.Core.Layer2
{
    public static class Route5VoxelPrefetchPatches
    {
        public const int ExpectedPatchCount = 4;

        private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags InstancePublic = BindingFlags.Instance | BindingFlags.Public;
        private const BindingFlags StaticPublic = BindingFlags.Static | BindingFlags.Public;
        private const double MeshingMarginMeters = 16.0;
        private static readonly SweptPredictionConfig Config = SweptPredictionConfig.Default;
        private static volatile Action<string> s_logWarn;
        private static int s_predictionWarningLogged;

        [ThreadStatic]
        private static MyVoxelPhysicsBody s_activeUpdateBody;

        [ThreadStatic]
        private static MyVoxelPhysicsBody[] s_activeBodyStack;

        [ThreadStatic]
        private static int s_activeBodyDepth;

        [ThreadStatic]
        private static long s_blockingBatchStart;

        [ThreadStatic]
        private static bool s_blockingBatchArmed;

        public static bool IsPatched => Route5TelemetryBus.IsPhysicsPatchActive;

        public static void SetActive(bool active)
        {
            Route5TelemetryBus.SetPhysicsPatchActive(active);
        }

        public static List<PatchTargetSpec> GetPatchTargetSpecs(Action<string> logWarn)
        {
            s_logWarn = logWarn;
            var specs = new List<PatchTargetSpec>(ExpectedPatchCount);
            Type bodyType = typeof(MyVoxelPhysicsBody);
            Type patchType = typeof(Route5VoxelPrefetchPatches);
            // Inspect the actual parameter type without binding to a Havok assembly name.
            MethodInfo blockingBatch = null;
            foreach (MethodInfo method in bodyType.GetMethods(InstanceNonPublic))
            {
                if (method.Name != "RequestShapeBatchBlockingInternal")
                {
                    continue;
                }

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 2 && parameters[0].ParameterType.FullName == "Havok.HkShapeBatch" &&
                    parameters[1].ParameterType == typeof(bool))
                {
                    blockingBatch = method;
                    break;
                }
            }

            // Patch the zero-modreq callers (MyVoxelMap / MyVoxelPhysics) instead of
            // MyVoxelPhysicsBody.UpdateAfterSimulation10 so Harmony 3 on .NET Framework 4.8
            // (Pulsar Legacy) does not hit MissingMethodException on get_WorldMatrixInvScaled()
            // modreq(InAttribute) during IL re-emission. Both callers delegate directly to Physics.UpdateAfterSimulation10().
            AddTargetSpec(
                specs,
                "MyVoxelMap.UpdateAfterSimulation10",
                typeof(MyVoxelMap).GetMethod("UpdateAfterSimulation10", InstancePublic, null, Type.EmptyTypes, null),
                patchType.GetMethod(nameof(UpdateVoxelBaseAfterSimulation10Prefix), StaticPublic),
                patchType.GetMethod(nameof(UpdateAfterSimulation10Postfix), StaticPublic),
                logWarn);

            Type voxelPhysicsType = typeof(MyVoxelMap).Assembly.GetType("Sandbox.Game.Entities.MyVoxelPhysics");
            AddTargetSpec(
                specs,
                "MyVoxelPhysics.UpdateAfterSimulation10",
                voxelPhysicsType != null
                    ? voxelPhysicsType.GetMethod("UpdateAfterSimulation10", InstancePublic, null, Type.EmptyTypes, null)
                    : null,
                patchType.GetMethod(nameof(UpdateVoxelBaseAfterSimulation10Prefix), StaticPublic),
                patchType.GetMethod(nameof(UpdateAfterSimulation10Postfix), StaticPublic),
                logWarn);

            AddTargetSpec(
                specs,
                "MyVoxelPhysicsBody.GetPrediction",
                bodyType.GetMethod("GetPrediction", InstanceNonPublic, null,
                    new[] { typeof(IMyEntity), typeof(BoundingBoxD).MakeByRefType() }, null),
                null,
                patchType.GetMethod(nameof(GetPredictionPostfix), StaticPublic),
                logWarn);

            AddTargetSpec(
                specs,
                "MyVoxelPhysicsBody.RequestShapeBatchBlockingInternal",
                blockingBatch,
                patchType.GetMethod(nameof(RequestShapeBatchBlockingInternalPrefix), StaticPublic),
                patchType.GetMethod(nameof(RequestShapeBatchBlockingInternalPostfix), StaticPublic),
                logWarn);

            return specs;
        }

        public static void UpdateVoxelBaseAfterSimulation10Prefix(MyVoxelBase __instance)
        {
            PushActiveUpdateBody(__instance != null ? __instance.Physics as MyVoxelPhysicsBody : null);
        }

        public static void UpdateAfterSimulation10Prefix(MyVoxelPhysicsBody __instance)
        {
            PushActiveUpdateBody(__instance);
        }

        public static void UpdateAfterSimulation10Postfix()
        {
            PopActiveUpdateBody();
        }

        private static void PushActiveUpdateBody(MyVoxelPhysicsBody body)
        {
            if (s_activeBodyStack == null)
            {
                s_activeBodyStack = new MyVoxelPhysicsBody[8];
            }

            int depth = s_activeBodyDepth;
            if (depth < s_activeBodyStack.Length)
            {
                s_activeBodyStack[depth] = s_activeUpdateBody;
            }

            s_activeBodyDepth = depth + 1;
            s_activeUpdateBody = body;
        }

        private static void PopActiveUpdateBody()
        {
            int depth = s_activeBodyDepth;
            if (depth <= 0)
            {
                s_activeUpdateBody = null;
                s_activeBodyDepth = 0;
                return;
            }

            depth--;
            s_activeBodyDepth = depth;
            s_activeUpdateBody = (s_activeBodyStack != null && depth < s_activeBodyStack.Length)
                ? s_activeBodyStack[depth]
                : null;
            if (s_activeBodyStack != null && depth < s_activeBodyStack.Length)
            {
                s_activeBodyStack[depth] = null;
            }
        }

        public static void GetPredictionPostfix(MyVoxelPhysicsBody __instance, IMyEntity entity, ref BoundingBoxD box)
        {
            try
            {
                ApplyPrediction(__instance, entity, ref box);
            }
            catch (Exception ex)
            {
                Route5TelemetryBus.RecordFallbackVanilla();
                WarnOnce(ex);
            }
        }

        private static void ApplyPrediction(MyVoxelPhysicsBody __instance, IMyEntity entity, ref BoundingBoxD box)
        {
            if (__instance == null || s_activeUpdateBody != __instance || !IsPatched)
            {
                return;
            }

            Route5TelemetryBus.RecordEvaluation();
            if (!Route5TelemetryBus.IsOptimizationEnabled || entity?.Physics == null || __instance.m_voxelMap == null)
            {
                Route5TelemetryBus.RecordFallbackVanilla();
                return;
            }

            var voxelMap = __instance.m_voxelMap;
            var planet = voxelMap.RootVoxel as MyPlanet;
            if (planet == null || !(planet.MaximumRadius > 0f))
            {
                Route5TelemetryBus.RecordFallbackVanilla();
                return;
            }

            Vector3D linearVelocity = entity.Physics.LinearVelocity;
            Vec3D velocity = ToVec(linearVelocity);
            double speedSquared = velocity.LengthSquared;
            double minSpeed = Config.MinSpeedMetersPerSecond;
            if (double.IsNaN(speedSquared) || double.IsInfinity(speedSquared) || speedSquared <= minSpeed * minSpeed)
            {
                Route5TelemetryBus.RecordFallbackVanilla();
                return;
            }

            BoundingBoxD worldBox = entity.WorldAABB;
            Aabb3D world = ToBox(worldBox);
            Aabb3D vanilla = ToBox(box);
            Vector3D center = worldBox.Center;
            double hullRadius = Math.Max(worldBox.HalfExtents.Length(), entity.LocalAABB.HalfExtents.Length());
            if (!world.IsValid || !vanilla.IsValid || double.IsNaN(hullRadius) || double.IsInfinity(hullRadius))
            {
                Route5TelemetryBus.RecordFallbackVanilla();
                return;
            }

            Vec3D acceleration = ToVec(MyGravityProviderSystem.CalculateNaturalGravityInPoint(center));
            var input = new PlanetaryClearanceInput
            {
                PlanetCenter = ToVec(planet.WorldMatrix.Translation),
                VerifiedOuterRadius = planet.MaximumRadius,
                StartPosition = ToVec(center),
                Velocity = velocity,
                Acceleration = acceleration,
                HorizonSeconds = Config.HorizonSeconds,
                HullRadius = hullRadius,
                ExtraSafetyMarginMeters = MeshingMarginMeters + Config.DefaultSafetyMarginMeters,
                VanillaEndpointBox = vanilla
            };

            if (VoxelPrefetchMath.EvaluatePlanetaryClearance(in input).IsProvenClear)
            {
                if (!box.Intersects(voxelMap.PositionComp.WorldAABB))
                {
                    Route5TelemetryBus.RecordFallbackVanilla();
                    return;
                }

                BoundingBoxD arcBox = BoundingBoxD.CreateMerged(worldBox, box);
                // Vanilla's endpoint uses linear velocity. Expand the linear sweep by
                // the largest gravity displacement anywhere in the prediction horizon.
                arcBox.Inflate(acceleration.Length * (Config.HorizonSeconds * Config.HorizonSeconds * 0.5));
                if (IsStorageModified(voxelMap, planet, arcBox))
                {
                    Route5TelemetryBus.RecordStorageVetoedSkip();
                    Route5TelemetryBus.RecordFallbackVanilla();
                    return;
                }

                Route5TelemetryBus.RecordOpenSkySkip();
                box = BoundingBoxD.CreateInvalid();
                return;
            }

            if (entity.Physics.AngularVelocity.LengthSquared() > 0.0009f)
            {
                // Keep the rotating hull represented even if the current world box is narrow.
                var extent = new Vec3D(hullRadius, hullRadius, hullRadius);
                world = new Aabb3D(input.StartPosition - extent, input.StartPosition + extent);
            }

            Aabb3D swept = VoxelPrefetchMath.ComputeSweptPredictionBox(world, velocity, acceleration, vanilla, Config);
            var prediction = new BoundingBoxD(ToWorld(swept.Min), ToWorld(swept.Max));
            if (prediction.Min == box.Min && prediction.Max == box.Max ||
                !prediction.Intersects(voxelMap.PositionComp.WorldAABB))
            {
                // A clipped forward sweep can stop short of this physics sector. Retain
                // vanilla wherever replacing it would lose that sector entirely.
                Route5TelemetryBus.RecordFallbackVanilla();
                return;
            }

            Route5TelemetryBus.RecordHighSpeedSwept();
            box = prediction;
        }

        public static void RequestShapeBatchBlockingInternalPrefix(MyVoxelPhysicsBody __instance)
        {
            s_blockingBatchArmed = false;
            if (!IsPatched || __instance == null || __instance.m_voxelMap == null || __instance.m_voxelMap.MarkedForClose)
            {
                return;
            }

            s_blockingBatchStart = Stopwatch.GetTimestamp();
            s_blockingBatchArmed = true;
        }

        public static void RequestShapeBatchBlockingInternalPostfix()
        {
            if (!s_blockingBatchArmed)
            {
                return;
            }

            s_blockingBatchArmed = false;
            if (!IsPatched)
            {
                return;
            }

            Route5TelemetryBus.RecordBlockingBatch(Stopwatch.GetTimestamp() - s_blockingBatchStart);
        }

        public static string FormatTelemetrySummary()
        {
            Route5TelemetrySnapshot snapshot = Route5TelemetryBus.GetSnapshot();
            double blockingMs = snapshot.BlockingBatchStopwatchTicks * (1000.0 / Stopwatch.Frequency);
            double meanMs = snapshot.BlockingBatches == 0 ? 0 : blockingMs / snapshot.BlockingBatches;
            return string.Format(CultureInfo.InvariantCulture,
                "[ROUTE5 DBG-05] physicsActive={0} physicsEnabled={1} clipmapActive={2} clipmapEnabled={3} " +
                "evaluations={4} openSkySkips={5} swept={6} storageVetoes={7} vanilla={8} " +
                "blockingBatches={9} blockingTicks={10} blockingMs={11:F3} blockingMsPerBatch={12:F3} " +
                "clipmapBiased={13} clipmapRecenters={14} clipmapFallback={15}",
                snapshot.IsPhysicsPatchActive, snapshot.IsOptimizationEnabled, snapshot.IsClipmapPatchActive,
                snapshot.IsClipmapLookaheadEnabled, snapshot.Evaluations, snapshot.OpenSkySkips, snapshot.HighSpeedSwept,
                snapshot.StorageVetoedSkips, snapshot.FallbackVanilla, snapshot.BlockingBatches,
                snapshot.BlockingBatchStopwatchTicks, blockingMs, meanMs, snapshot.ClipmapBiased,
                snapshot.ClipmapRecenters, snapshot.ClipmapFallback);
        }

        private static bool IsStorageModified(MyVoxelBase voxelMap, MyPlanet planet, BoundingBoxD box)
        {
            var storage = voxelMap.Storage as MyStorageBase;
            if (storage == null || (storage.CachedWrites && storage.HasPendingWrites))
            {
                return true;
            }

            // Mirror Keen's world-to-sector transform, then restore the root-storage offset.
            // Expand for LOD1's 16 m cells and check beyond the sector edge into storage too.
            BoundingBoxD local = box.TransformFast(voxelMap.PositionComp.WorldMatrixInvScaled);
            local.Translate(voxelMap.SizeInMetresHalf + voxelMap.StorageMin);
            local.Inflate(MeshingMarginMeters);
            if (!ToBox(local).IsValid)
            {
                return true;
            }

            Vector3I size = storage.Size;
            if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
            {
                return true;
            }

            var storageBox = new BoundingBoxI(
                new Vector3I(FloorClamped(local.Min.X, size.X), FloorClamped(local.Min.Y, size.Y), FloorClamped(local.Min.Z, size.Z)),
                new Vector3I(FloorClamped(local.Max.X, size.X), FloorClamped(local.Max.Y, size.Y), FloorClamped(local.Max.Z, size.Z)));
            var provider = planet.Provider;
            return storage.IsRangeModified(ref storageBox) ||
                provider == null || provider.Intersect(storageBox, 0) != ContainmentType.Disjoint ||
                (storage.CachedWrites && storage.HasPendingWrites);
        }

        private static void WarnOnce(Exception error)
        {
            Action<string> warn = s_logWarn;
            if (warn == null || Interlocked.Exchange(ref s_predictionWarningLogged, 1) != 0)
            {
                return;
            }

            try
            {
                warn("Route 5 prediction failed; retaining vanilla: " + error.Message);
            }
            catch (Exception)
            {
                // Logging must not interrupt the vanilla update or its thread-local cleanup.
            }
        }

        private static int FloorClamped(double coordinate, int size)
        {
            return (int)Math.Max(0, Math.Min(Math.Floor(coordinate), size - 1));
        }

        private static Vec3D ToVec(Vector3D value) => new Vec3D(value.X, value.Y, value.Z);
        private static Vector3D ToWorld(Vec3D value) => new Vector3D(value.X, value.Y, value.Z);
        private static Aabb3D ToBox(BoundingBoxD box) => new Aabb3D(ToVec(box.Min), ToVec(box.Max));

        private static void AddTargetSpec(
            List<PatchTargetSpec> specs,
            string name,
            MethodBase target,
            MethodInfo prefix,
            MethodInfo postfix,
            Action<string> logWarn)
        {
            if (target == null || target is MethodInfo method && method.ReturnType != typeof(void))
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
    }
}
