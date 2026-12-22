using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Rev.EngineCore
{
    public struct Vec3D
    {
        public double X;
        public double Y;
        public double Z;

        public Vec3D(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public double LengthSquared => Dot(this, this);
        public double Length => Math.Sqrt(LengthSquared);
        public bool IsFinite => VoxelPrefetchMath.IsFinite(X) && VoxelPrefetchMath.IsFinite(Y) && VoxelPrefetchMath.IsFinite(Z);

        public static double Dot(Vec3D a, Vec3D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static Vec3D operator +(Vec3D a, Vec3D b) => new Vec3D(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3D operator -(Vec3D a, Vec3D b) => new Vec3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3D operator -(Vec3D value) => new Vec3D(-value.X, -value.Y, -value.Z);
        public static Vec3D operator *(Vec3D value, double scale) => new Vec3D(value.X * scale, value.Y * scale, value.Z * scale);
        public static Vec3D operator *(double scale, Vec3D value) => value * scale;
        public static Vec3D operator /(Vec3D value, double scale) => new Vec3D(value.X / scale, value.Y / scale, value.Z / scale);
    }

    public struct Aabb3D
    {
        public Vec3D Min;
        public Vec3D Max;

        public Aabb3D(Vec3D min, Vec3D max)
        {
            Min = min;
            Max = max;
        }

        public Vec3D Center => Min * 0.5 + Max * 0.5;
        public Vec3D Extents => Max - Min;
        public Vec3D HalfExtents => Max * 0.5 - Min * 0.5;
        public bool IsValid => Min.IsFinite && Max.IsFinite && Min.X <= Max.X && Min.Y <= Max.Y && Min.Z <= Max.Z;

        public Aabb3D Include(Aabb3D other)
        {
            return new Aabb3D(
                new Vec3D(Math.Min(Min.X, other.Min.X), Math.Min(Min.Y, other.Min.Y), Math.Min(Min.Z, other.Min.Z)),
                new Vec3D(Math.Max(Max.X, other.Max.X), Math.Max(Max.Y, other.Max.Y), Math.Max(Max.Z, other.Max.Z)));
        }

        public Aabb3D Inflate(double meters)
        {
            var padding = new Vec3D(meters, meters, meters);
            return new Aabb3D(Min - padding, Max + padding);
        }

        public Aabb3D Translate(Vec3D offset) => new Aabb3D(Min + offset, Max + offset);

        public bool Intersects(Aabb3D other)
        {
            return IsValid && other.IsValid &&
                Max.X >= other.Min.X && Min.X <= other.Max.X &&
                Max.Y >= other.Min.Y && Min.Y <= other.Max.Y &&
                Max.Z >= other.Min.Z && Min.Z <= other.Max.Z;
        }
    }

    public enum PrefetchDecisionKind
    {
        FallbackVanilla = 0,
        OpenSkySkipped = 1,
        HighSpeedSwept = 2
    }

    public struct PlanetaryClearanceInput
    {
        public Vec3D PlanetCenter;
        public double VerifiedOuterRadius;
        public Vec3D StartPosition;
        public Vec3D Velocity;
        public Vec3D Acceleration;
        public double HorizonSeconds;
        public double HullRadius;
        public double ExtraSafetyMarginMeters;
        public Aabb3D VanillaEndpointBox;
    }

    public struct PlanetaryClearanceResult
    {
        public bool IsProvenClear;
        public double ArcMinRadialDistance;
        public double EndpointBoxMinRadialDistance;
        public double RequiredThreshold;
        public double SagittaError;
    }

    public struct SweptPredictionConfig
    {
        public double MinSpeedMetersPerSecond;
        public double HorizonSeconds;
        public int SubstepCount;
        public double MaxSweptSpanMeters;
        public int MaxSweptCells;
        public double CellSizeMeters;
        public double HullPaddingMeters;
        public double DefaultSafetyMarginMeters;

        public static SweptPredictionConfig Default => new SweptPredictionConfig
        {
            MinSpeedMetersPerSecond = 80.0,
            HorizonSeconds = 1.0,
            SubstepCount = 4,
            MaxSweptSpanMeters = 240.0,
            MaxSweptCells = 1200,
            CellSizeMeters = 8.0,
            HullPaddingMeters = 8.0,
            DefaultSafetyMarginMeters = 60.0
        };
    }

    public struct ClipmapLeadConfig
    {
        public double MinSpeedMetersPerSecond;
        public double LeadTimeSeconds;
        public double MaxLeadMeters;
        public double MaxTeleportDeltaMeters;
        public double MaxSampleDtSeconds;
        public double MinSampleDtSeconds;
        public double SmoothingAlpha;
        public double StopSpeedEpsilon;

        public static ClipmapLeadConfig Default => new ClipmapLeadConfig
        {
            MinSpeedMetersPerSecond = 25.0,
            LeadTimeSeconds = 0.35,
            MaxLeadMeters = 96.0,
            MaxTeleportDeltaMeters = 250.0,
            MaxSampleDtSeconds = 0.5,
            MinSampleDtSeconds = 1e-4,
            SmoothingAlpha = 0.25,
            StopSpeedEpsilon = 2.0
        };
    }

    public struct ClipmapLeadResult
    {
        public bool ApplyLead;
        public bool ForceUnbiasedRecenter;
        public Vec3D WorldLeadOffset;
    }

    public static class VoxelPrefetchMath
    {
        private const double DegenerateChordSquared = 1e-12;
        private const int SpanRefinementSteps = 8;

        public static PlanetaryClearanceResult EvaluatePlanetaryClearance(in PlanetaryClearanceInput input)
        {
            if (!input.PlanetCenter.IsFinite || !input.StartPosition.IsFinite || !input.Velocity.IsFinite ||
                !input.Acceleration.IsFinite || !IsFinite(input.VerifiedOuterRadius) || input.VerifiedOuterRadius <= 0 ||
                !NonNegativeFinite(input.HorizonSeconds) || !NonNegativeFinite(input.HullRadius) ||
                !NonNegativeFinite(input.ExtraSafetyMarginMeters) || !input.VanillaEndpointBox.IsValid)
            {
                return default(PlanetaryClearanceResult);
            }

            double horizon = input.HorizonSeconds;
            Vec3D p = input.StartPosition - input.PlanetCenter;
            Vec3D d = PositionOffset(input.Velocity, input.Acceleration, horizon);
            double chordSquared = d.LengthSquared;
            double projection = Vec3D.Dot(p, d);
            if (!p.IsFinite || !IsFinite(chordSquared) || !IsFinite(projection))
            {
                return default(PlanetaryClearanceResult);
            }

            double t = chordSquared > DegenerateChordSquared
                ? Clamp(-projection / chordSquared, 0, 1)
                : ((2 * projection < -chordSquared) ? 1.0 : 0.0);
            double chordMinimum = (p + d * t).Length;
            // For a tiny but nonzero chord the endpoint is only an approximation. Do not prove
            // clearance within one chord length of the shell using that approximation.
            double chordUncertainty = chordSquared <= DegenerateChordSquared ? Math.Sqrt(chordSquared) : 0;
            double sagitta = input.Acceleration.Length * (horizon * horizon / 8.0);
            double endpointThreshold = input.VerifiedOuterRadius + input.ExtraSafetyMarginMeters;
            double threshold = endpointThreshold + input.HullRadius + sagitta;
            Aabb3D box = input.VanillaEndpointBox;
            Vec3D center = input.PlanetCenter;
            var nearest = new Vec3D(
                Clamp(center.X, box.Min.X, box.Max.X),
                Clamp(center.Y, box.Min.Y, box.Max.Y),
                Clamp(center.Z, box.Min.Z, box.Max.Z));
            double endpointMinimum = (nearest - center).Length;

            return new PlanetaryClearanceResult
            {
                IsProvenClear = IsFinite(chordMinimum) && IsFinite(threshold) && IsFinite(endpointMinimum) &&
                    chordMinimum - chordUncertainty > threshold && endpointMinimum > endpointThreshold,
                ArcMinRadialDistance = chordMinimum,
                EndpointBoxMinRadialDistance = endpointMinimum,
                RequiredThreshold = threshold,
                SagittaError = sagitta
            };
        }

        public static Aabb3D ComputeSweptPredictionBox(
            Aabb3D entityWorldBox, Vec3D velocity, Vec3D acceleration, Aabb3D vanillaEndpointBox, SweptPredictionConfig config)
        {
            double speedSquared = velocity.LengthSquared;
            if (!entityWorldBox.IsValid || !vanillaEndpointBox.IsValid || !IsFinite(speedSquared) || !acceleration.IsFinite ||
                !NonNegativeFinite(config.MinSpeedMetersPerSecond) ||
                speedSquared <= config.MinSpeedMetersPerSecond * config.MinSpeedMetersPerSecond ||
                !IsFinite(config.HorizonSeconds) || config.HorizonSeconds <= 0 || config.SubstepCount <= 0 ||
                !IsFinite(config.MaxSweptSpanMeters) || config.MaxSweptSpanMeters <= 0 ||
                config.MaxSweptCells <= 0 || !IsFinite(config.CellSizeMeters) || config.CellSizeMeters <= 0 ||
                !NonNegativeFinite(config.HullPaddingMeters) || !NonNegativeFinite(config.DefaultSafetyMarginMeters))
            {
                return vanillaEndpointBox;
            }

            Aabb3D start = entityWorldBox.Inflate(config.HullPaddingMeters);
            if (!FitsSpan(start, config))
            {
                return vanillaEndpointBox;
            }

            // Each axis is quadratic. Include any turning point as well as the sampled endpoints
            // so a reversal between substeps cannot escape the broad-phase box.
            var turns = new Vec3D(-velocity.X / acceleration.X, -velocity.Y / acceleration.Y, -velocity.Z / acceleration.Z);
            Aabb3D swept = start;
            double previousTime = 0;
            for (int step = 0; step < config.SubstepCount; step++)
            {
                double endTime = config.HorizonSeconds * ((step + 1.0) / config.SubstepCount);
                Aabb3D candidate = BoundArc(start, velocity, acceleration, turns, endTime);
                if (!candidate.IsValid)
                {
                    return vanillaEndpointBox;
                }

                if (!FitsSpan(candidate, config))
                {
                    // Shorten time, not individual components: the box still covers one
                    // contiguous forward arc from the hull through its bounded endpoint.
                    for (int i = 0; i < SpanRefinementSteps; i++)
                    {
                        double middle = previousTime + (endTime - previousTime) * 0.5;
                        candidate = BoundArc(start, velocity, acceleration, turns, middle);
                        if (FitsSpan(candidate, config))
                        {
                            previousTime = middle;
                            swept = candidate;
                        }
                        else
                        {
                            endTime = middle;
                        }
                    }

                    if (previousTime == 0)
                    {
                        return vanillaEndpointBox;
                    }

                    break;
                }

                swept = candidate;
                previousTime = endTime;
            }

            Aabb3D withVanilla = swept.Include(vanillaEndpointBox);
            if (FitsSpan(withVanilla, config))
            {
                return withVanilla;
            }

            return previousTime < config.HorizonSeconds * 0.5 ? vanillaEndpointBox : swept;
        }

        public static bool TryComputeCoveragePreservingLead(
            long realLocalX, long realLocalY, long realLocalZ, double desiredLocalDx, double desiredLocalDy, double desiredLocalDz,
            long ring0HalfRange, long cellSize, long minRequiredNearEyeMargin,
            out double safeLocalDx, out double safeLocalDy, out double safeLocalDz)
        {
            safeLocalDx = safeLocalDy = safeLocalDz = 0;
            if (ring0HalfRange <= 0 || cellSize <= 0 || minRequiredNearEyeMargin < 0 ||
                !IsFinite(desiredLocalDx) || !IsFinite(desiredLocalDy) || !IsFinite(desiredLocalDz))
            {
                return false;
            }

            // The min edge only snaps outward. The max edge can contract by cellSize - 1
            // integer meters (an even cell's last meter), so negative lead has less room.
            // These limits hold for every phase, not just the current snapped bounds.
            long positiveLimit = ring0HalfRange - minRequiredNearEyeMargin;
            long negativeLimit = positiveLimit - (cellSize - 1);
            if (positiveLimit < 0 || negativeLimit < 0)
            {
                return false;
            }

            double dx = Clamp(desiredLocalDx, -negativeLimit, positiveLimit);
            double dy = Clamp(desiredLocalDy, -negativeLimit, positiveLimit);
            double dz = Clamp(desiredLocalDz, -negativeLimit, positiveLimit);
            if (dx == 0 && dy == 0 && dz == 0)
            {
                return false;
            }

            try
            {
                // Truncating a fractional real and biased eye can differ by up to ceil(|d|).
                if (!PreservesNearEyeRingCoverage(realLocalX, realLocalY, realLocalZ,
                    ShiftAwayFromZero(realLocalX, dx), ShiftAwayFromZero(realLocalY, dy), ShiftAwayFromZero(realLocalZ, dz),
                    ring0HalfRange, cellSize, minRequiredNearEyeMargin))
                {
                    return false;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            safeLocalDx = dx;
            safeLocalDy = dy;
            safeLocalDz = dz;
            return true;
        }

        public static bool PreservesNearEyeRingCoverage(
            long realLocalX, long realLocalY, long realLocalZ, long leadLocalX, long leadLocalY, long leadLocalZ,
            long ring0HalfRange, long cellSize, long minRequiredNearEyeMargin)
        {
            if (ring0HalfRange <= 0 || cellSize <= 0 || minRequiredNearEyeMargin < 0)
            {
                return false;
            }

            try
            {
                return AxisHasMargin(realLocalX, realLocalX, ring0HalfRange, cellSize, minRequiredNearEyeMargin) &&
                    AxisHasMargin(realLocalY, realLocalY, ring0HalfRange, cellSize, minRequiredNearEyeMargin) &&
                    AxisHasMargin(realLocalZ, realLocalZ, ring0HalfRange, cellSize, minRequiredNearEyeMargin) &&
                    AxisHasMargin(realLocalX, leadLocalX, ring0HalfRange, cellSize, minRequiredNearEyeMargin) &&
                    AxisHasMargin(realLocalY, leadLocalY, ring0HalfRange, cellSize, minRequiredNearEyeMargin) &&
                    AxisHasMargin(realLocalZ, leadLocalZ, ring0HalfRange, cellSize, minRequiredNearEyeMargin);
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        internal static bool NonNegativeFinite(double value) => value >= 0 && IsFinite(value);

        private static double Clamp(double value, double min, double max) => Math.Max(min, Math.Min(value, max));

        private static Vec3D PositionOffset(Vec3D velocity, Vec3D acceleration, double time)
        {
            return (velocity + acceleration * (time * 0.5)) * time;
        }

        private static Aabb3D BoundArc(Aabb3D start, Vec3D velocity, Vec3D acceleration, Vec3D turns, double time)
        {
            Vec3D end = PositionOffset(velocity, acceleration, time);
            Vec3D turn = new Vec3D(
                turns.X > 0 && turns.X < time ? 0.5 * velocity.X * turns.X : end.X,
                turns.Y > 0 && turns.Y < time ? 0.5 * velocity.Y * turns.Y : end.Y,
                turns.Z > 0 && turns.Z < time ? 0.5 * velocity.Z * turns.Z : end.Z);
            return new Aabb3D(
                start.Min + new Vec3D(Math.Min(0, Math.Min(end.X, turn.X)), Math.Min(0, Math.Min(end.Y, turn.Y)), Math.Min(0, Math.Min(end.Z, turn.Z))),
                start.Max + new Vec3D(Math.Max(0, Math.Max(end.X, turn.X)), Math.Max(0, Math.Max(end.Y, turn.Y)), Math.Max(0, Math.Max(end.Z, turn.Z))));
        }

        private static bool FitsSpan(Aabb3D box, SweptPredictionConfig config)
        {
            Vec3D span = box.Extents;
            double cap = config.MaxSweptSpanMeters;
            double cellSize = config.CellSizeMeters;
            return box.IsValid && span.X <= cap && span.Y <= cap && span.Z <= cap &&
                Math.Max(1.0, Math.Ceiling(span.X / cellSize)) *
                Math.Max(1.0, Math.Ceiling(span.Y / cellSize)) *
                Math.Max(1.0, Math.Ceiling(span.Z / cellSize)) <= config.MaxSweptCells;
        }

        private static long ShiftAwayFromZero(long coordinate, double offset)
        {
            return checked(coordinate + (long)(offset < 0 ? Math.Floor(offset) : Math.Ceiling(offset)));
        }

        private static bool AxisHasMargin(long real, long center, long halfRange, long cellSize, long margin)
        {
            checked
            {
                // Keen floors both endpoints to cells, then rounds min down and max up to even
                // cell indices. Snapping the center alone gives different bounds at transitions.
                long min = (FloorCell(center - halfRange, cellSize) & ~1L) * cellSize;
                long maxCell = FloorCell(center + halfRange, cellSize);
                long max = (maxCell + (maxCell & 1L)) * cellSize;
                return real - margin >= min && real + margin <= max;
            }
        }

        private static long FloorCell(long coordinate, long cellSize)
        {
            long cell = coordinate / cellSize;
            return coordinate < 0 && coordinate % cellSize != 0 ? cell - 1 : cell;
        }
    }

    public sealed class ClipmapLookaheadState
    {
        private bool _hasSample;
        private Vec3D _previousEye;
        private double _previousTime;
        private Vec3D _smoothedVelocity;

        // Set by the caller only when vanilla actually commits a biased layout.
        public bool WasLastLayoutBiased { get; set; }

        public ClipmapLeadResult UpdateSample(Vec3D realWorldEye, double monotonicSeconds, ClipmapLeadConfig config)
        {
            if (!realWorldEye.IsFinite || !VoxelPrefetchMath.IsFinite(monotonicSeconds) || !IsValid(config))
            {
                _hasSample = false;
                return ResetVelocity();
            }

            bool hadSample = _hasSample;
            double dt = monotonicSeconds - _previousTime;
            Vec3D delta = realWorldEye - _previousEye;
            _previousTime = monotonicSeconds;
            _previousEye = realWorldEye;
            _hasSample = true;

            if (!hadSample || dt < config.MinSampleDtSeconds || dt > config.MaxSampleDtSeconds ||
                !VoxelPrefetchMath.IsFinite(delta.LengthSquared) ||
                delta.LengthSquared > config.MaxTeleportDeltaMeters * config.MaxTeleportDeltaMeters)
            {
                return ResetVelocity();
            }

            Vec3D velocity = delta / dt;
            double measuredSpeed = velocity.Length;
            if (!VoxelPrefetchMath.IsFinite(measuredSpeed) || measuredSpeed < config.StopSpeedEpsilon)
            {
                return ResetVelocity();
            }

            // Discard stale momentum on a reversal; a lead must not trail the new travel direction.
            if (Vec3D.Dot(velocity, _smoothedVelocity) < 0)
            {
                _smoothedVelocity = default(Vec3D);
            }

            _smoothedVelocity = _smoothedVelocity * (1 - config.SmoothingAlpha) + velocity * config.SmoothingAlpha;
            double speed = _smoothedVelocity.Length;
            if (!VoxelPrefetchMath.IsFinite(speed) || speed < config.StopSpeedEpsilon)
            {
                return ResetVelocity();
            }

            if (speed <= config.MinSpeedMetersPerSecond)
            {
                return RecenterIfBiased();
            }

            // Cap before multiplying by velocity so large but finite samples cannot overflow the lead.
            double scale = Math.Min(config.LeadTimeSeconds, config.MaxLeadMeters / speed);
            return new ClipmapLeadResult { ApplyLead = true, WorldLeadOffset = _smoothedVelocity * scale };
        }

        private ClipmapLeadResult ResetVelocity()
        {
            _smoothedVelocity = default(Vec3D);
            return RecenterIfBiased();
        }

        private ClipmapLeadResult RecenterIfBiased()
        {
            bool recenter = WasLastLayoutBiased;
            WasLastLayoutBiased = false;
            return new ClipmapLeadResult { ForceUnbiasedRecenter = recenter };
        }

        private static bool IsValid(ClipmapLeadConfig config)
        {
            return VoxelPrefetchMath.NonNegativeFinite(config.MinSpeedMetersPerSecond) &&
                config.LeadTimeSeconds > 0 && VoxelPrefetchMath.IsFinite(config.LeadTimeSeconds) &&
                config.MaxLeadMeters > 0 && VoxelPrefetchMath.IsFinite(config.MaxLeadMeters) &&
                VoxelPrefetchMath.NonNegativeFinite(config.MaxTeleportDeltaMeters) &&
                config.MinSampleDtSeconds > 0 && config.MaxSampleDtSeconds >= config.MinSampleDtSeconds &&
                VoxelPrefetchMath.IsFinite(config.MaxSampleDtSeconds) &&
                config.SmoothingAlpha > 0 && config.SmoothingAlpha <= 1 &&
                VoxelPrefetchMath.NonNegativeFinite(config.StopSpeedEpsilon);
        }
    }

    public struct Route5TelemetrySnapshot
    {
        public bool IsPhysicsPatchActive;
        public bool IsClipmapPatchActive;
        public bool IsOptimizationEnabled;
        public bool IsClipmapLookaheadEnabled;
        public long Evaluations;
        public long OpenSkySkips;
        public long HighSpeedSwept;
        public long StorageVetoedSkips;
        public long FallbackVanilla;
        public long BlockingBatches;
        public long BlockingBatchStopwatchTicks;
        public long ClipmapBiased;
        public long ClipmapRecenters;
        public long ClipmapFallback;
    }

    /// <summary>AppDomain-wide DBG-05 counters. Snapshots and resets are atomic per field.</summary>
    public static class Route5TelemetryBus
    {
        public const string AppDomainKey = "Rev.EngineCore.Route5.v1";
        private const string BankKey = "CounterBank";
        private static readonly long[] Bank = GetOrCreateBank();

        private enum Slot
        {
            PhysicsActive, ClipmapActive, OptimizationEnabled, ClipmapEnabled,
            Evaluations, OpenSkySkips, HighSpeedSwept, StorageVetoedSkips, FallbackVanilla,
            BlockingBatches, BlockingTicks, ClipmapBiased, ClipmapRecenters, ClipmapFallback, Count
        }

        public static bool IsPhysicsPatchActive => Read(Slot.PhysicsActive) != 0;
        public static bool IsClipmapPatchActive => Read(Slot.ClipmapActive) != 0;
        public static bool IsOptimizationEnabled => Read(Slot.OptimizationEnabled) != 0;
        public static bool IsClipmapLookaheadEnabled => Read(Slot.ClipmapEnabled) != 0;

        public static void SetPhysicsPatchActive(bool active) => Write(Slot.PhysicsActive, active);
        public static void SetClipmapPatchActive(bool active) => Write(Slot.ClipmapActive, active);
        public static void SetOptimizationEnabled(bool enabled) => Write(Slot.OptimizationEnabled, enabled);
        public static void SetClipmapLookaheadEnabled(bool enabled) => Write(Slot.ClipmapEnabled, enabled);

        public static void RecordEvaluation() => Increment(Slot.Evaluations);
        public static void RecordOpenSkySkip() => Increment(Slot.OpenSkySkips);
        public static void RecordHighSpeedSwept() => Increment(Slot.HighSpeedSwept);
        public static void RecordStorageVetoedSkip() => Increment(Slot.StorageVetoedSkips);
        public static void RecordFallbackVanilla() => Increment(Slot.FallbackVanilla);
        public static void RecordClipmapBiased() => Increment(Slot.ClipmapBiased);
        public static void RecordClipmapRecenter() => Increment(Slot.ClipmapRecenters);
        public static void RecordClipmapFallback() => Increment(Slot.ClipmapFallback);

        public static void RecordBlockingBatch(long elapsedStopwatchTicks)
        {
            Interlocked.Add(ref Bank[(int)Slot.BlockingTicks], elapsedStopwatchTicks);
            Increment(Slot.BlockingBatches);
        }

        public static Route5TelemetrySnapshot GetSnapshot()
        {
            return new Route5TelemetrySnapshot
            {
                IsPhysicsPatchActive = IsPhysicsPatchActive,
                IsClipmapPatchActive = IsClipmapPatchActive,
                IsOptimizationEnabled = IsOptimizationEnabled,
                IsClipmapLookaheadEnabled = IsClipmapLookaheadEnabled,
                Evaluations = Read(Slot.Evaluations),
                OpenSkySkips = Read(Slot.OpenSkySkips),
                HighSpeedSwept = Read(Slot.HighSpeedSwept),
                StorageVetoedSkips = Read(Slot.StorageVetoedSkips),
                FallbackVanilla = Read(Slot.FallbackVanilla),
                BlockingBatches = Read(Slot.BlockingBatches),
                BlockingBatchStopwatchTicks = Read(Slot.BlockingTicks),
                ClipmapBiased = Read(Slot.ClipmapBiased),
                ClipmapRecenters = Read(Slot.ClipmapRecenters),
                ClipmapFallback = Read(Slot.ClipmapFallback)
            };
        }

        public static void ResetCounters()
        {
            for (int i = (int)Slot.Evaluations; i < Bank.Length; i++)
            {
                Interlocked.Exchange(ref Bank[i], 0);
            }
        }

        public static void ResetForTests()
        {
            // Keep the shared bank identity: other loaded copies may already have cached it.
            ResetCounters();
            SetPhysicsPatchActive(false);
            SetClipmapPatchActive(false);
            SetOptimizationEnabled(true);
            SetClipmapLookaheadEnabled(true);
        }

        private static long Read(Slot slot) => Interlocked.Read(ref Bank[(int)slot]);
        private static void Write(Slot slot, bool value) => Interlocked.Exchange(ref Bank[(int)slot], value ? 1L : 0L);
        private static void Increment(Slot slot) => Interlocked.Increment(ref Bank[(int)slot]);

        private static long[] GetOrCreateBank()
        {
            // Synchronize first publication even across separate plugin load contexts. Only
            // BCL objects cross the boundary, and hot-path calls use the cached array directly.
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
                    bank[(int)Slot.ClipmapEnabled] = 1;
                    store[BankKey] = bank;
                    return bank;
                }

                return (long[])value;
            }
        }
    }
}
