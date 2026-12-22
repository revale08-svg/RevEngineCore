using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Rev.EngineCore;
using Sandbox;
using Sandbox.Game.Multiplayer;
using VRage;
using VRage.Voxels.Clipmap;
using VRageMath;

namespace Revale.Core.Pulsar
{
    public static class Route5ClipmapLookaheadPatch
    {
        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly ClipmapLeadConfig Config = ClipmapLeadConfig.Default;
        private static readonly double SecondsPerTick = 1.0 / Stopwatch.Frequency;
        private static readonly object InstallLock = new object();
        private static readonly MethodInfo PrefixMethod = GetCallback(nameof(UpdatePrefix));
        private static readonly MethodInfo PostfixMethod = GetCallback(nameof(UpdatePostfix));
        private static readonly MethodInfo FinalizerMethod = GetCallback(nameof(UpdateFinalizer));

        private static readonly ConditionalWeakTable<object, ClipmapLookaheadState> States =
            new ConditionalWeakTable<object, ClipmapLookaheadState>();

        private static Harmony s_harmony;
        private static MethodInfo s_target;
        private static volatile ClipmapFields s_fields;

        public static bool TryInstall(Harmony harmony, Action<string> log)
        {
            if (harmony == null || Sync.IsDedicated || MySandboxGame.IsDedicated)
            {
                return false;
            }

            lock (InstallLock)
            {
                if (s_harmony != null)
                {
                    return true;
                }

                try
                {
                    var target = typeof(MyVoxelClipmap).GetMethod("Update", InstanceAny, null,
                        new[] { typeof(MatrixD).MakeByRefType(), typeof(BoundingFrustumD), typeof(float), typeof(bool) }, null);
                    if (target == null || target.ReturnType != typeof(void))
                    {
                        log?.Invoke("Route 5 clipmap disabled: SE 1.211 MyVoxelClipmap.Update signature not found.");
                        return false;
                    }

                    s_fields = new ClipmapFields();
                    s_target = target;
                    s_harmony = harmony;
                    harmony.Patch(target, new HarmonyMethod(PrefixMethod), new HarmonyMethod(PostfixMethod),
                        finalizer: new HarmonyMethod(FinalizerMethod));
                    Route5TelemetryBus.SetClipmapPatchActive(true);
                    return true;
                }
                catch (Exception ex)
                {
                    try
                    {
                        Uninstall();
                    }
                    catch (Exception cleanupError)
                    {
                        log?.Invoke("Route 5 clipmap patch rollback failed: " + cleanupError.Message);
                    }

                    log?.Invoke("Route 5 clipmap disabled: " + ex.Message);
                    return false;
                }
            }
        }

        public static void Uninstall()
        {
            lock (InstallLock)
            {
                s_fields = null;
                Route5TelemetryBus.SetClipmapPatchActive(false);
                if (s_harmony == null)
                {
                    return;
                }

                s_harmony.Unpatch(s_target, PrefixMethod);
                s_harmony.Unpatch(s_target, PostfixMethod);
                s_harmony.Unpatch(s_target, FinalizerMethod);
                s_harmony = null;
                s_target = null;
            }
        }

        private static void UpdatePrefix(MyVoxelClipmap __instance, ref MatrixD view, out UpdatePatchState __state)
        {
            __state = default(UpdatePatchState);
            ClipmapFields fields = s_fields;
            if (fields == null || Sync.IsDedicated || MySandboxGame.IsDedicated)
            {
                return;
            }

            // Read applied settings and clear the move cache under Keen's own recursive lock.
            // Update's nested acquisition is a no-op; its Idle/Calculate transitions are unchanged.
            __state.Lock = fields.UpdateLock(__instance).AcquireExclusiveRecursiveUsing(fields.LockOwner(__instance));
            ref Vector3L? last = ref fields.LastPosition(__instance);
            if (!Route5TelemetryBus.IsClipmapLookaheadEnabled)
            {
                if (States.TryGetValue(__instance, out ClipmapLookaheadState disabledCamera))
                {
                    States.Remove(__instance);
                    if (disabledCamera.WasLastLayoutBiased)
                    {
                        disabledCamera.WasLastLayoutBiased = false;
                        last = null;
                        Route5TelemetryBus.RecordClipmapRecenter();
                        return;
                    }
                }

                Route5TelemetryBus.RecordClipmapFallback();
                return;
            }

            var camera = States.GetOrCreateValue(__instance);
            Vector3D realEye = view.Translation;
            ClipmapLeadResult sample = camera.UpdateSample(new Vec3D(realEye.X, realEye.Y, realEye.Z),
                Stopwatch.GetTimestamp() * SecondsPerTick, Config);

            if (sample.ApplyLead && last.HasValue)
            {
                if (TryGetCoveragePreservingEye(__instance, fields, realEye, sample.WorldLeadOffset, out Vector3D biasedEye))
                {
                    __state.Camera = camera;
                    __state.Fields = fields;
                    __state.LastPosition = last.Value;
                    __state.OriginalEye = realEye;
                    view.Translation = biasedEye;
                    return;
                }
            }

            if (sample.ForceUnbiasedRecenter || camera.WasLastLayoutBiased)
            {
                camera.WasLastLayoutBiased = false;
                if (last.HasValue)
                {
                    // When Busy, null stays latched until vanilla MoveUpdate consumes it.
                    // Do not apply another lead while a vanilla placement is pending.
                    last = null;
                    Route5TelemetryBus.RecordClipmapRecenter();
                    return;
                }
            }

            Route5TelemetryBus.RecordClipmapFallback();
        }

        private static void UpdatePostfix(MyVoxelClipmap __instance, ref MatrixD view, ref UpdatePatchState __state)
        {
            CompleteUpdate(__instance, ref view, ref __state, true);
        }

        private static Exception UpdateFinalizer(MyVoxelClipmap __instance, ref MatrixD view, ref UpdatePatchState __state, Exception __exception)
        {
            CompleteUpdate(__instance, ref view, ref __state, false);
            return __exception;
        }

        private static void CompleteUpdate(MyVoxelClipmap instance, ref MatrixD view, ref UpdatePatchState state, bool completed)
        {
            if (state.Camera != null)
            {
                view.Translation = state.OriginalEye;
                Vector3L? last = state.Fields.LastPosition(instance);
                if (last.HasValue && last.Value != state.LastPosition)
                {
                    // Record committed layouts, not calls returned early due to pending work.
                    state.Camera.WasLastLayoutBiased = true;
                    if (completed)
                    {
                        Route5TelemetryBus.RecordClipmapBiased();
                    }
                }
                else if (completed)
                {
                    Route5TelemetryBus.RecordClipmapFallback();
                }
            }

            state.Lock.Dispose();
            state = default(UpdatePatchState);
        }

        private static bool TryGetCoveragePreservingEye(
            MyVoxelClipmap instance, ClipmapFields fields, Vector3D realEye, Vec3D offset, out Vector3D biasedEye)
        {
            biasedEye = realEye;
            MatrixD worldToLocal = fields.WorldToLocal(instance);
            Vector3D real = Vector3D.Transform(realEye, worldToLocal);
            int[] ranges = fields.Ranges(instance);
            int cellSize = fields.CellSize(instance);
            Vector3I size = fields.VoxelSize(instance);
            if (ranges == null || ranges.Length == 0 || cellSize <= 0 || ranges[0] <= 0 || ranges[0] == int.MaxValue)
            {
                return false;
            }

            // Ring bounds are clipped at the voxel-map edges. Require one cell of real-eye
            // margin there as well, plus one meter for the engine's truncating Vector3L cast.
            long margin = (long)cellSize + 1;
            if (!(real.X >= margin && real.X <= (long)size.X - margin &&
                  real.Y >= margin && real.Y <= (long)size.Y - margin &&
                  real.Z >= margin && real.Z <= (long)size.Z - margin))
            {
                return false;
            }

            var realLocal = new Vector3L(real);
            var worldOffset = new Vector3D(offset.X, offset.Y, offset.Z);
            Vector3D desired = Vector3D.TransformNormal(worldOffset, worldToLocal);
            if (!VoxelPrefetchMath.TryComputeCoveragePreservingLead(realLocal.X, realLocal.Y, realLocal.Z,
                desired.X, desired.Y, desired.Z, ranges[0], cellSize, margin, out double dx, out double dy, out double dz))
            {
                return false;
            }

            if (dx != desired.X || dy != desired.Y || dz != desired.Z)
            {
                worldOffset = Vector3D.TransformNormal(new Vector3D(dx, dy, dz), instance.LocalToWorld);
            }

            biasedEye = realEye + worldOffset;
            Vector3D biased = Vector3D.Transform(biasedEye, worldToLocal);
            if (!FitsVoxelCoordinate(biased.X) || !FitsVoxelCoordinate(biased.Y) || !FitsVoxelCoordinate(biased.Z))
            {
                return false;
            }

            var biasedLocal = new Vector3L(biased);
            return VoxelPrefetchMath.PreservesNearEyeRingCoverage(realLocal.X, realLocal.Y, realLocal.Z,
                biasedLocal.X, biasedLocal.Y, biasedLocal.Z, ranges[0], cellSize, margin);
        }

        private static bool FitsVoxelCoordinate(double value) => value >= int.MinValue && value <= int.MaxValue;

        private static MethodInfo GetCallback(string name) => typeof(Route5ClipmapLookaheadPatch).GetMethod(name, StaticNonPublic);

        private static AccessTools.FieldRef<MyVoxelClipmap, T> GetField<T>(string name)
        {
            var field = typeof(MyVoxelClipmap).GetField(name, InstanceAny);
            if (field == null || field.FieldType != typeof(T))
            {
                throw new MissingFieldException(typeof(MyVoxelClipmap).FullName, name);
            }

            return AccessTools.FieldRefAccess<MyVoxelClipmap, T>(field);
        }

        private sealed class ClipmapFields
        {
            public readonly AccessTools.FieldRef<MyVoxelClipmap, MatrixD> WorldToLocal = GetField<MatrixD>("m_worldToLocal");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, int> CellSize = GetField<int>("CellSize");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, int[]> Ranges = GetField<int[]>("Ranges");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, Vector3I> VoxelSize = GetField<Vector3I>("m_voxelSize");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, Vector3L?> LastPosition = GetField<Vector3L?>("m_lastPosition");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, FastResourceLock> UpdateLock = GetField<FastResourceLock>("m_lock");
            public readonly AccessTools.FieldRef<MyVoxelClipmap, Ref<int>> LockOwner = GetField<Ref<int>>("m_lockOwner");
        }

        private struct UpdatePatchState
        {
            public FastResourceLockExtensions.MyOwnedExclusiveLock Lock;
            public ClipmapLookaheadState Camera;
            public ClipmapFields Fields;
            public Vector3L LastPosition;
            public Vector3D OriginalEye;
        }
    }
}
